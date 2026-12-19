namespace Tillstone.Payments;

public class StellarPaymentData
{
    public string TransactionHash { get; set; } = "";
    public string From { get; set; } = "";
    // Set for path payments: what the customer actually sent, for example "0.4516373 XLM".
    public string PaidWith { get; set; } = "";
}
