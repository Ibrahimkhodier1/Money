using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ZatcaConnector.Api.Storage;

/// <summary>
/// Storage abstraction. The included implementation keeps JSON/XML files on disk, which is enough for a
/// single-server deployment. Swap in a database implementation (e.g. EF Core + PostgreSQL / SQL Server)
/// when you need several servers or high volume.
/// </summary>
public interface IConnectorStore
{
    IReadOnlyCollection<TenantRecord> Tenants();
    TenantRecord? FindTenant(string id);
    TenantRecord? FindTenantByApiKeyHash(string hash);
    void SaveTenant(TenantRecord tenant);

    InvoiceRecord? FindInvoice(string tenantId, string invoiceId);
    InvoiceRecord? FindInvoiceByNumber(string tenantId, string invoiceNumber);
    IEnumerable<InvoiceRecord> Invoices(string tenantId);
    void SaveInvoice(InvoiceRecord invoice);
    void SaveInvoiceXml(string tenantId, string invoiceId, string kind, string xml);
    string? ReadInvoiceXml(string tenantId, string invoiceId, string kind);
}

public sealed class FileStore : IConnectorStore
{
    private readonly string _root;
    private readonly object _gate = new();
    private readonly ConcurrentDictionary<string, TenantRecord> _tenants = new();
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, InvoiceRecord>> _invoices = new();

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public FileStore(string root)
    {
        _root = Path.GetFullPath(root);
        Directory.CreateDirectory(Path.Combine(_root, "tenants"));
        foreach (var file in Directory.EnumerateFiles(Path.Combine(_root, "tenants"), "tenant.json", SearchOption.AllDirectories))
        {
            var t = JsonSerializer.Deserialize<TenantRecord>(File.ReadAllText(file), Json);
            if (t != null) _tenants[t.Id] = t;
        }
    }

    public IReadOnlyCollection<TenantRecord> Tenants() => _tenants.Values.ToList();
    public TenantRecord? FindTenant(string id) => _tenants.GetValueOrDefault(id);
    public TenantRecord? FindTenantByApiKeyHash(string hash) => _tenants.Values.FirstOrDefault(t => t.ApiKeyHash == hash);

    public void SaveTenant(TenantRecord tenant)
    {
        lock (_gate)
        {
            WriteAtomic(Path.Combine(TenantDir(tenant.Id), "tenant.json"), JsonSerializer.Serialize(tenant, Json));
            _tenants[tenant.Id] = tenant;
        }
    }

    public InvoiceRecord? FindInvoice(string tenantId, string invoiceId) => Index(tenantId).GetValueOrDefault(invoiceId);

    public InvoiceRecord? FindInvoiceByNumber(string tenantId, string invoiceNumber) =>
        Index(tenantId).Values.FirstOrDefault(i => string.Equals(i.InvoiceNumber, invoiceNumber, StringComparison.Ordinal));

    public IEnumerable<InvoiceRecord> Invoices(string tenantId) => Index(tenantId).Values.OrderByDescending(i => i.Icv);

    public void SaveInvoice(InvoiceRecord invoice)
    {
        lock (_gate)
        {
            WriteAtomic(Path.Combine(TenantDir(invoice.TenantId), "invoices", invoice.Id + ".json"), JsonSerializer.Serialize(invoice, Json));
            Index(invoice.TenantId)[invoice.Id] = invoice;
        }
    }

    public void SaveInvoiceXml(string tenantId, string invoiceId, string kind, string xml)
    {
        lock (_gate) WriteAtomic(Path.Combine(TenantDir(tenantId), "xml", $"{invoiceId}.{kind}.xml"), xml);
    }

    public string? ReadInvoiceXml(string tenantId, string invoiceId, string kind)
    {
        var p = Path.Combine(TenantDir(tenantId), "xml", $"{invoiceId}.{kind}.xml");
        return File.Exists(p) ? File.ReadAllText(p) : null;
    }

    private ConcurrentDictionary<string, InvoiceRecord> Index(string tenantId) =>
        _invoices.GetOrAdd(tenantId, id =>
        {
            var dict = new ConcurrentDictionary<string, InvoiceRecord>();
            var dir = Path.Combine(TenantDir(id), "invoices");
            if (Directory.Exists(dir))
                foreach (var f in Directory.EnumerateFiles(dir, "*.json"))
                {
                    var r = JsonSerializer.Deserialize<InvoiceRecord>(File.ReadAllText(f), Json);
                    if (r != null) dict[r.Id] = r;
                }
            return dict;
        });

    private string TenantDir(string id)
    {
        if (id.Any(c => !char.IsLetterOrDigit(c) && c != '-')) throw new ArgumentException("Invalid tenant id.");
        return Path.Combine(_root, "tenants", id);
    }

    private static void WriteAtomic(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, content, new System.Text.UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }
}
