using System.Formats.Asn1;
using System.Numerics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace ZatcaConnector.Core.Crypto;

/// <summary>
/// A ZATCA-issued certificate (CSID) plus the EGS private key, with everything the signer needs
/// precomputed: certificate hash, issuer name, serial number, public key and the CA's signature.
/// </summary>
public sealed class SigningCredentials : IDisposable
{
    /// <summary>The certificate as Base64 DER text (what goes into ds:X509Certificate).</summary>
    public string CertificateBase64 { get; }
    public X509Certificate2 Certificate { get; }
    public ECDsa PrivateKey { get; }
    public string CertificateHash { get; }
    public string IssuerName { get; }
    public string SerialNumber { get; }
    public byte[] PublicKeyDer { get; }
    public byte[] CertificateSignature { get; }

    public SigningCredentials(string certificateBase64, ECDsa privateKey)
    {
        CertificateBase64 = NormalizeCertificate(certificateBase64);
        var der = Convert.FromBase64String(CertificateBase64);
        Certificate = new X509Certificate2(der);
        PrivateKey = privateKey;
        CertificateHash = InvoiceHasher.HexDigestBase64(CertificateBase64);
        IssuerName = Certificate.IssuerName.Name;
        SerialNumber = new BigInteger(Certificate.GetSerialNumber(), isUnsigned: true, isBigEndian: false).ToString();
        PublicKeyDer = Certificate.PublicKey.ExportSubjectPublicKeyInfo();
        CertificateSignature = ReadCertificateSignature(der);
    }

    /// <summary>True if the certificate's public key belongs to this private key.</summary>
    public bool KeyMatchesCertificate()
    {
        var mine = PrivateKey.ExportSubjectPublicKeyInfo();
        return mine.AsSpan().SequenceEqual(PublicKeyDer);
    }

    /// <summary>
    /// Accepts a PEM certificate, raw Base64 DER, or ZATCA's "binarySecurityToken"
    /// (which is Base64 of the Base64 certificate text) and returns Base64 DER text.
    /// </summary>
    public static string NormalizeCertificate(string input)
    {
        var s = input.Trim();
        if (s.Contains("-----BEGIN"))
            s = string.Concat(s.Split('\n').Where(l => !l.StartsWith("-----")).Select(l => l.Trim()));
        s = s.Replace("\r", "").Replace("\n", "").Trim();
        // binarySecurityToken: decoding once yields ASCII text starting with "MII".
        try
        {
            var once = Convert.FromBase64String(s);
            if (once.Length > 3 && once[0] == (byte)'M' && once[1] == (byte)'I' && once[2] == (byte)'I')
                return Encoding.ASCII.GetString(once).Trim();
        }
        catch (FormatException) { }
        return s;
    }

    public static ECDsa LoadPrivateKey(string pemOrBase64)
    {
        var key = ECDsa.Create();
        var s = pemOrBase64.Trim();
        if (s.Contains("-----BEGIN"))
        {
            key.ImportFromPem(s);
            return key;
        }
        var bytes = Convert.FromBase64String(s);
        try { key.ImportPkcs8PrivateKey(bytes, out _); }
        catch (CryptographicException) { key.ImportECPrivateKey(bytes, out _); }
        return key;
    }

    private static byte[] ReadCertificateSignature(byte[] der)
    {
        var reader = new AsnReader(der, AsnEncodingRules.DER);
        var cert = reader.ReadSequence();
        cert.ReadEncodedValue();              // tbsCertificate
        cert.ReadEncodedValue();              // signatureAlgorithm
        return cert.ReadBitString(out _);     // signatureValue
    }

    public void Dispose()
    {
        Certificate.Dispose();
        PrivateKey.Dispose();
    }
}
