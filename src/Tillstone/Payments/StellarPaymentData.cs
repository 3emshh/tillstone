using System.Collections.Generic;

namespace Tillstone.Payments;

public class StellarPaymentData
{
    public string TransactionHash { get; set; } = "";
    public string From { get; set; } = "";
    // Set for path payments: what the customer actually sent, for example "0.4516373 XLM".
    public string PaidWith { get; set; } = "";
    // Set when the merchant linked the payment to the invoice, instead of the listener by its memo.
    public bool LinkedByHand { get; set; }
    // Empty for payments that were stored before refunds existed.
    public List<StellarRefund> Refunds { get; set; } = new();
}
