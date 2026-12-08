using System.Text;

namespace ZatcaConnector.Core.Crypto;

/// <summary>
/// ZATCA QR payload: TLV (1-byte tag, 1-byte length, value), Base64 encoded.
/// Tags 1-8 for all invoices, tag 9 (CA signature of the certificate) for simplified invoices only.
/// </summary>
public static class QrCode
{
    public sealed record Fields(
        string SellerName, string VatNumber, string Timestamp, string TotalWithVat, string VatTotal,
        string InvoiceHash, string SignatureValue, byte[] PublicKey, byte[]? CertificateSignature);

    public static string Build(Fields f)
    {
        using var ms = new MemoryStream();
        void Add(byte tag, byte[] value)
        {
            if (value.Length > 255) throw new ArgumentException($"QR tag {tag} is longer than 255 bytes.");
            ms.WriteByte(tag);
            ms.WriteByte((byte)value.Length);
            ms.Write(value);
        }
        Add(1, Encoding.UTF8.GetBytes(f.SellerName));
        Add(2, Encoding.UTF8.GetBytes(f.VatNumber));
        Add(3, Encoding.UTF8.GetBytes(f.Timestamp));
        Add(4, Encoding.UTF8.GetBytes(f.TotalWithVat));
        Add(5, Encoding.UTF8.GetBytes(f.VatTotal));
        Add(6, Encoding.UTF8.GetBytes(f.InvoiceHash));
        Add(7, Encoding.UTF8.GetBytes(f.SignatureValue));
        Add(8, f.PublicKey);
        if (f.CertificateSignature != null) Add(9, f.CertificateSignature);
        return Convert.ToBase64String(ms.ToArray());
    }

    public static Dictionary<int, byte[]> Decode(string base64)
    {
        var data = Convert.FromBase64String(base64);
        var result = new Dictionary<int, byte[]>();
        var i = 0;
        while (i + 2 <= data.Length)
        {
            int tag = data[i], len = data[i + 1];
            result[tag] = data[(i + 2)..(i + 2 + len)];
            i += 2 + len;
        }
        return result;
    }
}
