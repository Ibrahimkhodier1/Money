using System.Text;
using System.Text.RegularExpressions;
using ZatcaConnector.Core.Models;

namespace ZatcaConnector.Core.Validation;

/// <summary>
/// Local checks for the most common ZATCA (BR-KSA) rejections, run before signing so that bad
/// input never consumes a number in the invoice chain. ZATCA's own validation still has the final word.
/// </summary>
public static partial class InvoiceValidator
{
    private static readonly HashSet<string> Categories = ["S", "Z", "E", "O"];
    private static readonly HashSet<string> SellerSchemes = ["CRN", "MOM", "MLS", "700", "SAG", "OTH"];

    [GeneratedRegex(@"^3\d{13}3$")] private static partial Regex VatRegex();
    [GeneratedRegex(@"^\d{4}$")] private static partial Regex FourDigits();
    [GeneratedRegex(@"^\d{5}$")] private static partial Regex FiveDigits();

    public static List<string> ValidateSeller(SellerInfo s)
    {
        var e = new List<string>();
        if (string.IsNullOrWhiteSpace(s.RegistrationName)) e.Add("seller.registrationName is required.");
        else if (Encoding.UTF8.GetByteCount(s.RegistrationName) > 255) e.Add("seller.registrationName is too long for the QR code (max 255 bytes).");
        if (!VatRegex().IsMatch(s.VatNumber ?? "")) e.Add("seller.vatNumber must be 15 digits starting and ending with 3.");
        if (!SellerSchemes.Contains(s.IdScheme ?? "")) e.Add("seller.idScheme must be one of CRN, MOM, MLS, 700, SAG, OTH.");
        if (string.IsNullOrWhiteSpace(s.IdValue)) e.Add("seller.idValue (e.g. CR number) is required.");
        ValidateAddress(s.Address, "seller.address", e, requireSaudiFormat: true);
        return e;
    }

    public static List<string> Validate(InvoiceInput inv)
    {
        var e = new List<string>();
        if (string.IsNullOrWhiteSpace(inv.InvoiceNumber)) e.Add("invoiceNumber is required.");
        else if (inv.InvoiceNumber.Length > 127) e.Add("invoiceNumber is too long.");
        if (string.IsNullOrWhiteSpace(inv.PaymentMeansCode)) e.Add("paymentMeansCode is required (10 cash, 30 credit, 42 bank, 48 card, 1 other).");

        if (inv.Kind != InvoiceKind.Invoice)
        {
            if (string.IsNullOrWhiteSpace(inv.BillingReference)) e.Add("billingReference (original invoice number) is required for credit/debit notes.");
            if (string.IsNullOrWhiteSpace(inv.Reason)) e.Add("reason is required for credit/debit notes.");
        }

        if (inv.Lines.Count == 0) e.Add("At least one line is required.");
        for (var i = 0; i < inv.Lines.Count; i++)
        {
            var l = inv.Lines[i];
            var p = $"lines[{i}]";
            if (string.IsNullOrWhiteSpace(l.Name)) e.Add($"{p}.name is required.");
            if (l.Quantity <= 0) e.Add($"{p}.quantity must be greater than 0.");
            if (l.UnitPrice < 0) e.Add($"{p}.unitPrice cannot be negative.");
            if (l.UnitDiscount < 0 || l.UnitDiscount > l.UnitPrice) e.Add($"{p}.unitDiscount must be between 0 and unitPrice.");
            var cat = (l.VatCategory ?? "").ToUpperInvariant();
            if (!Categories.Contains(cat)) e.Add($"{p}.vatCategory must be S, Z, E or O.");
            else if (cat == "S" && l.VatRate <= 0) e.Add($"{p}.vatRate must be greater than 0 for category S.");
            else if (cat != "S")
            {
                if (l.VatRate != 0) e.Add($"{p}.vatRate must be 0 for category {cat}.");
                if (string.IsNullOrWhiteSpace(l.ExemptionReasonCode)) e.Add($"{p}.exemptionReasonCode is required for category {cat} (e.g. VATEX-SA-29).");
                if (string.IsNullOrWhiteSpace(l.ExemptionReason)) e.Add($"{p}.exemptionReason is required for category {cat}.");
            }
        }

        var b = inv.Buyer;
        if (inv.Category == InvoiceCategory.Standard)
        {
            if (b == null) e.Add("buyer is required for standard (B2B) invoices.");
            else
            {
                if (string.IsNullOrWhiteSpace(b.Name)) e.Add("buyer.name is required for standard invoices.");
                if (string.IsNullOrWhiteSpace(b.VatNumber) && string.IsNullOrWhiteSpace(b.IdValue))
                    e.Add("buyer.vatNumber or buyer.idValue is required for standard invoices.");
                if (b.Address == null) e.Add("buyer.address is required for standard invoices.");
                else ValidateAddress(b.Address, "buyer.address", e, requireSaudiFormat: b.Address.CountryCode == "SA");
            }
        }
        if (b != null && !string.IsNullOrWhiteSpace(b.VatNumber) && !VatRegex().IsMatch(b.VatNumber))
            e.Add("buyer.vatNumber must be 15 digits starting and ending with 3.");
        if (b != null && !string.IsNullOrWhiteSpace(b.IdValue) && string.IsNullOrWhiteSpace(b.IdScheme))
            e.Add("buyer.idScheme is required when buyer.idValue is set (e.g. CRN, NAT, IQA, PAS, TIN, OTH).");
        return e;
    }

    private static void ValidateAddress(Address? a, string p, List<string> e, bool requireSaudiFormat)
    {
        if (a == null) { e.Add($"{p} is required."); return; }
        if (string.IsNullOrWhiteSpace(a.Street)) e.Add($"{p}.street is required.");
        if (string.IsNullOrWhiteSpace(a.City)) e.Add($"{p}.city is required.");
        if (string.IsNullOrWhiteSpace(a.District)) e.Add($"{p}.district is required.");
        if (string.IsNullOrWhiteSpace(a.CountryCode) || a.CountryCode.Length != 2) e.Add($"{p}.countryCode must be a 2-letter code.");
        if (requireSaudiFormat)
        {
            if (!FourDigits().IsMatch(a.BuildingNumber ?? "")) e.Add($"{p}.buildingNumber must be 4 digits.");
            if (!FiveDigits().IsMatch(a.PostalCode ?? "")) e.Add($"{p}.postalCode must be 5 digits.");
            if (!string.IsNullOrWhiteSpace(a.AdditionalNumber) && !FourDigits().IsMatch(a.AdditionalNumber)) e.Add($"{p}.additionalNumber must be 4 digits.");
        }
    }
}
