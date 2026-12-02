namespace InvoiceKit;

/// <summary>The VAT of an invoice at one rate: the net taxed at it and the VAT, rounded to the Rappen.</summary>
public sealed record VatSummaryLine(decimal Rate, decimal Net, decimal Vat);
