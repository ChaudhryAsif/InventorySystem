using System.ComponentModel.DataAnnotations;

namespace InventorySystem.Core.Models
{
    [System.ComponentModel.DataAnnotations.Schema.Table("SaleInvoice")]
    public class SaleInvoice
    {
        public bool IsCancelled { get; set; }
        public DateTime? CancelledUtc { get; set; }
        public string? CancelledBy { get; set; }
        [System.ComponentModel.DataAnnotations.MaxLength(500)] public string? CancellationReason { get; set; }

        [Key]
        public int SaleId { get; set; }
        public int? ProductionOrderId { get; set; }
        public ProductionOrder? ProductionOrder { get; set; }
        /// <summary>Outward gate pass this invoice was made from; null for normal and production sales.</summary>
        public int? GatePassId { get; set; }

        public DateTime? SaleDate { get; set; }

        [StringLength(20)]
        public string? CustomerID { get; set; }

        public int? BranchID { get; set; }

        public int? PaymentMode { get; set; }

        [StringLength(20)]
        public string? RefNo { get; set; }

        public decimal? GSTPer { get; set; }

        public decimal? GSTAmount { get; set; }

        public decimal? Discount { get; set; }

        public decimal? FreightExp { get; set; }

        public decimal? OtherExp { get; set; }

        public decimal? TotalAmount { get; set; }

        public decimal? NetAmount { get; set; }

        [StringLength(500)]
        public string? Remarks { get; set; }

        public int? UserNo { get; set; }

        /// <summary>Voucher posted to the double-entry ledger for this invoice, if PostToGeneralLedger is enabled.</summary>
        public int? GLVoucherId { get; set; }

        public ICollection<SaleInvoiceBody>? SaleInvoiceBodies { get; set; }
    }

    /// <summary>One gate pass used by a sale invoice; an invoice can use several, a pass can be invoiced more than once.</summary>
    [System.ComponentModel.DataAnnotations.Schema.Table("SaleInvoiceGatePasses")]
    public class SaleInvoiceGatePass
    {
        [Key] public int Id { get; set; }
        public int SaleId { get; set; }
        public int GatePassId { get; set; }
    }
}
