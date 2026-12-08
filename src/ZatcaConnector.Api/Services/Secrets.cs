using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using ZatcaConnector.Api.Storage;
using ZatcaConnector.Core.Crypto;

namespace ZatcaConnector.Api.Services;

/// <summary>Encrypts private keys and ZATCA secrets at rest and caches ready-to-use signing credentials.</summary>
public sealed class Secrets(IDataProtectionProvider provider)
{
    private readonly IDataProtector _p = provider.CreateProtector("ZatcaConnector.Secrets.v1");
    private readonly ConcurrentDictionary<string, (string Stamp, SigningCredentials Creds)> _cache = new();

    public string Protect(string plain) => _p.Protect(plain);
    public string Unprotect(string cipher) => _p.Unprotect(cipher);

    public static string NewApiKey() => "zc_" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
        .Replace('+', '-').Replace('/', '_').TrimEnd('=');

    public static string HashApiKey(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    public static bool FixedTimeEquals(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    /// <summary>Production signing credentials for an onboarded tenant (cached until the certificate changes).</summary>
    public SigningCredentials CredentialsFor(TenantRecord t)
    {
        if (t.EncryptedPrivateKey == null || t.EncryptedProductionToken == null)
            throw new InvalidOperationException("Tenant has not completed onboarding.");
        var stamp = t.EncryptedProductionToken;
        if (_cache.TryGetValue(t.Id, out var hit) && hit.Stamp == stamp) return hit.Creds;
        var creds = new SigningCredentials(Unprotect(t.EncryptedProductionToken), SigningCredentials.LoadPrivateKey(Unprotect(t.EncryptedPrivateKey)));
        _cache[t.Id] = (stamp, creds);
        return creds;
    }

    public void Forget(string tenantId) => _cache.TryRemove(tenantId, out _);
}
