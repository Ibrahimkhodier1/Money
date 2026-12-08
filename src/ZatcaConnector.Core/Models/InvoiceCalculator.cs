using System.Globalization;

namespace ZatcaConnector.Core.Models;

public sealed record CalculatedLine(
    int Id,
    InvoiceLineInput Input,
    decimal NetUnitPrice,   // unit price after discount
    decimal NetAmount,      // quantity * net unit price, rounded to 2 decimals
    decimal VatAmount,      // rounded to 2 decimals
    decimal AmountWithVat);

public sealed record TaxSubtotal(
    string Category,
    decimal Rate,
    decimal TaxableAmount,
    decimal TaxAmount,
    string? ExemptionReasonCode,
    string? ExemptionReason);

public sealed record CalculatedInvoice(
    IReadOnlyList<CalculatedLine> Lines,
    IReadOnlyList<TaxSubtotal> Subtotals,
    decimal LineExtensionTotal,
    decimal TaxExclusiveTotal,
    decimal VatTotal,
    decimal TaxInclusiveTotal,
    decimal PayableAmount);

/// <summary>
/// Calculates line amounts, VAT per category and document totals using ZATCA / EN 16931 rounding
/// (2 decimals, half away from zero). VAT per category = taxable amount x rate, rounded.
/// </summary>
public static class InvoiceCalculator
{
    public static decimal R2(decimal v) => Math.Round(v, 2, MidpointRounding.AwayFromZero);

    public static CalculatedInvoice Calculate(InvoiceInput input)
    {
        var lines = new List<CalculatedLine>();
        var id = 1;
        foreach (var l in input.Lines)
        {
            var netUnit = l.UnitPrice - l.UnitDiscount;
            var net = R2(l.Quantity * netUnit);
            var vat = R2(net * l.VatRate / 100m);
            lines.Add(new CalculatedLine(id++, l, netUnit, net, vat, net + vat));
        }

        var subtotals = lines
            .GroupBy(l => (Cat: l.Input.VatCategory.ToUpperInvariant(), l.Input.VatRate, l.Input.ExemptionReasonCode))
            .Select(g =>
            {
                var taxable = g.Sum(x => x.NetAmount);
                return new TaxSubtotal(g.Key.Cat, g.Key.VatRate, taxable, R2(taxable * g.Key.VatRate / 100m),
                    g.Key.ExemptionReasonCode, g.First().Input.ExemptionReason);
            })
            .ToList();

        var lineTotal = lines.Sum(l => l.NetAmount);
        var vatTotal = subtotals.Sum(s => s.TaxAmount);
        var inclusive = lineTotal + vatTotal;
        return new CalculatedInvoice(lines, subtotals, lineTotal, lineTotal, vatTotal, inclusive, inclusive);
    }

    public static string Money(decimal v) => R2(v).ToString("0.00", CultureInfo.InvariantCulture);
    public static string Qty(decimal v) => v.ToString("0.######", CultureInfo.InvariantCulture);
    public static string Price(decimal v) => v.ToString("0.00######", CultureInfo.InvariantCulture);
    public static string Rate(decimal v) => v.ToString("0.00", CultureInfo.InvariantCulture);
}
