using ZatcaConnector.Core.Models;

namespace ZatcaConnector.Core.Fatoora;

/// <summary>
/// The test documents ZATCA requires before it issues a production CSID: for every invoice category the
/// EGS supports (standard and/or simplified) one invoice, one credit note and one debit note.
/// </summary>
public static class ComplianceSamples
{
    public static IEnumerable<InvoiceInput> For(string invoiceTypes)
    {
        var flags = (invoiceTypes ?? "1100").PadRight(4, '0');
        if (flags[0] == '1') foreach (var d in Set(InvoiceCategory.Standard)) yield return d;
        if (flags[1] == '1') foreach (var d in Set(InvoiceCategory.Simplified)) yield return d;
    }

    private static IEnumerable<InvoiceInput> Set(InvoiceCategory cat)
    {
        var prefix = cat == InvoiceCategory.Standard ? "STD" : "SIM";
        var buyer = new BuyerInfo
        {
            Name = "Fatoora Samples LTD",
            VatNumber = "399999999800003",
            Address = new Address { Street = "Salah Al-Din", BuildingNumber = "1111", District = "Al-Murooj", City = "Riyadh", PostalCode = "12222" }
        };
        List<InvoiceLineInput> Lines() => [new InvoiceLineInput { Name = "Compliance test item", Quantity = 2, UnitPrice = 50m }];

        yield return new InvoiceInput { InvoiceNumber = $"{prefix}-COMP-INV-1", Kind = InvoiceKind.Invoice, Category = cat, Buyer = buyer, Lines = Lines() };
        yield return new InvoiceInput { InvoiceNumber = $"{prefix}-COMP-CRN-1", Kind = InvoiceKind.CreditNote, Category = cat, Buyer = buyer, Lines = Lines(), BillingReference = $"{prefix}-COMP-INV-1", Reason = "Returned items" };
        yield return new InvoiceInput { InvoiceNumber = $"{prefix}-COMP-DBN-1", Kind = InvoiceKind.DebitNote, Category = cat, Buyer = buyer, Lines = Lines(), BillingReference = $"{prefix}-COMP-INV-1", Reason = "Price adjustment" };
    }
}
