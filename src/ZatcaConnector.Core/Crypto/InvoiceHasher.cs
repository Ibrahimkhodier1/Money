using System.Security.Cryptography;
using System.Security.Cryptography.Xml;
using System.Text;
using System.Xml;

namespace ZatcaConnector.Core.Crypto;

/// <summary>
/// Computes the ZATCA invoice hash exactly like the official SDK:
/// remove ext:UBLExtensions, the root cac:Signature and the QR AdditionalDocumentReference
/// (leaving surrounding whitespace untouched), canonicalize (C14N), SHA-256, Base64.
/// Verified against the signed sample invoices shipped with ZATCA's SDK.
/// </summary>
public static class InvoiceHasher
{
    private const string NsExt = "urn:oasis:names:specification:ubl:schema:xsd:CommonExtensionComponents-2";
    private const string NsCac = "urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2";
    private const string NsCbc = "urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2";

    public static string ComputeHash(string invoiceXml)
    {
        var doc = LoadPreservingWhitespace(invoiceXml);
        var ns = new XmlNamespaceManager(doc.NameTable);
        ns.AddNamespace("ext", NsExt);
        ns.AddNamespace("cac", NsCac);
        ns.AddNamespace("cbc", NsCbc);

        foreach (var xpath in new[] { "//ext:UBLExtensions", "/*/cac:Signature", "//cac:AdditionalDocumentReference[cbc:ID='QR']" })
        {
            var nodes = doc.SelectNodes(xpath, ns);
            if (nodes == null) continue;
            foreach (XmlNode n in nodes.Cast<XmlNode>().ToList()) n.ParentNode!.RemoveChild(n);
        }

        var c14n = new XmlDsigC14NTransform(includeComments: false);
        c14n.LoadInput(doc);
        using var stream = (Stream)c14n.GetOutput(typeof(Stream));
        return Convert.ToBase64String(SHA256.HashData(stream));
    }

    internal static XmlDocument LoadPreservingWhitespace(string xml)
    {
        var doc = new XmlDocument { PreserveWhitespace = true, XmlResolver = null };
        using var reader = XmlReader.Create(new StringReader(xml),
            new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        doc.Load(reader);
        return doc;
    }

    /// <summary>SHA-256 → lowercase hex → Base64 (ZATCA's format for certificate and signed-properties digests).</summary>
    public static string HexDigestBase64(string text) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant()));
}
