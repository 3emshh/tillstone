using System.Collections.Generic;
using Tillstone.Payments;

namespace Tillstone.Controllers;

public class StellarRefundViewModel
{
    public string StoreId { get; set; }
    public string InvoiceId { get; set; }
    public string PaymentId { get; set; }
    public string Currency { get; set; }
    public string Paid { get; set; }
    public string Refundable { get; set; }
    public bool CanRefund { get; set; }
    // Empty when a refund to the address the payment came from can get lost.
    public string From { get; set; }
    public bool FromSharedAccount { get; set; }
    public List<(StellarRefund Refund, string Link)> Refunds { get; set; } = new();
}
