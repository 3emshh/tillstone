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
    public string From { get; set; }
    public List<(StellarRefund Refund, string Link)> Refunds { get; set; } = new();
}
