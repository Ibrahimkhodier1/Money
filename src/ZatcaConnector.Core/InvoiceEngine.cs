using ZatcaConnector.Core.Crypto;
using ZatcaConnector.Core.Models;
using ZatcaConnector.Core.Validation;
using ZatcaConnector.Core.Xml;

namespace ZatcaConnector.Core;

public sealed record PreparedInvoice(
    SignedInvoice Signed,
    CalculatedInvoice Totals,
    string Uuid,
    long Icv,
    DateOnly IssueDate,
    TimeOnly IssueTime);

public sealed class InvoiceValidationException(IReadOnlyList<string> errors)
    : Exception("Invoice validation failed: " + string.Join(" ", errors))
{
    public IReadOnlyList<string> Errors { get; } = errors;
}

/// <summary>One call: validate → calculate → build UBL XML → hash → sign → QR.</summary>
public static class InvoiceEngine
{
    private static readonly TimeZoneInfo Riyadh = FindRiyadh();

    public static DateTime NowInRiyadh() => TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, Riyadh);

    public static PreparedInvoice Prepare(InvoiceInput input, SellerInfo seller, SigningCredentials creds,
        long icv, string previousInvoiceHash, DateTime? nowRiyadh = null, string? uuid = null)
    {
        var errors = InvoiceValidator.Validate(input);
        if (errors.Count > 0) throw new InvoiceValidationException(errors);

        var now = nowRiyadh ?? NowInRiyadh();
        var issueDate = input.IssueDate ?? DateOnly.FromDateTime(now);
        var issueTime = input.IssueTime ?? TimeOnly.FromDateTime(now);
        issueTime = new TimeOnly(issueTime.Hour, issueTime.Minute, issueTime.Second);

        var calc = InvoiceCalculator.Calculate(input);
        var chain = new ChainInfo(icv, previousInvoiceHash, uuid ?? Guid.NewGuid().ToString());
        var xml = UblInvoiceBuilder.Build(input, seller, calc, chain, issueDate, issueTime);

        var signed = InvoiceSigner.Sign(xml, creds,
            isSimplified: input.Category == InvoiceCategory.Simplified,
            qrSellerName: seller.RegistrationName,
            qrVatNumber: seller.VatNumber,
            qrTimestamp: $"{issueDate:yyyy-MM-dd}T{issueTime:HH\\:mm\\:ss}",
            qrTotalWithVat: InvoiceCalculator.Money(calc.TaxInclusiveTotal),
            qrVatTotal: InvoiceCalculator.Money(calc.VatTotal),
            signingTimeLocal: now);

        return new PreparedInvoice(signed, calc, chain.Uuid, icv, issueDate, issueTime);
    }

    private static TimeZoneInfo FindRiyadh()
    {
        foreach (var id in new[] { "Asia/Riyadh", "Arab Standard Time" })
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
            catch (TimeZoneNotFoundException) { }
            catch (InvalidTimeZoneException) { }
        }
        return TimeZoneInfo.CreateCustomTimeZone("Riyadh", TimeSpan.FromHours(3), "Riyadh", "Riyadh");
    }
}
