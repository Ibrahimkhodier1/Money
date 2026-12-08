using System.Text.Json.Serialization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using ZatcaConnector.Api.Mock;
using ZatcaConnector.Api.Services;
using ZatcaConnector.Api.Storage;
using ZatcaConnector.Core;
using ZatcaConnector.Core.Crypto;
using ZatcaConnector.Core.Fatoora;
using ZatcaConnector.Core.Models;
using ZatcaConnector.Core.Validation;

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<ConnectorOptions>(builder.Configuration.GetSection("Connector"));
var options = builder.Configuration.GetSection("Connector").Get<ConnectorOptions>() ?? new ConnectorOptions();
var dataDir = Path.GetFullPath(options.DataDirectory, builder.Environment.ContentRootPath);

var dp = builder.Services.AddDataProtection()
    .SetApplicationName("ZatcaConnector")
    .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(dataDir, "dp-keys")));
if (OperatingSystem.IsWindows()) dp.ProtectKeysWithDpapi();

builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
    o.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
});
builder.Services.AddHttpClient("fatoora", c => c.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddSingleton<IConnectorStore>(_ => new FileStore(dataDir));
builder.Services.AddSingleton<Secrets>();
builder.Services.AddSingleton<FatooraFactory>();
builder.Services.AddSingleton<OnboardingService>();
builder.Services.AddSingleton<InvoiceService>();
builder.Services.AddHostedService<RetryWorker>();

var app = builder.Build();

if (string.IsNullOrWhiteSpace(options.AdminApiKey))
    app.Logger.LogWarning("Connector:AdminApiKey is not set — /admin endpoints are disabled.");
if (options.EnableMockZatca)
{
    app.Logger.LogWarning("MOCK ZATCA IS ENABLED at /mock-zatca. For testing only.");
    app.MapMockZatca();
}

// Map errors to clean JSON responses.
app.Use(async (ctx, next) =>
{
    try { await next(); }
    catch (InvoiceValidationException ex) { await Results.Json(new { error = "validation_failed", errors = ex.Errors }, statusCode: 400).ExecuteAsync(ctx); }
    catch (ConflictException ex) { await Results.Json(new { error = "conflict", message = ex.Message, existingId = ex.ExistingId }, statusCode: 409).ExecuteAsync(ctx); }
    catch (BadHttpRequestException ex) { await Results.Json(new { error = "bad_request", message = ex.Message }, statusCode: 400).ExecuteAsync(ctx); }
});

app.MapGet("/health", () => Results.Ok(new { status = "ok", time = DateTime.UtcNow }));

// ───────────────────────── Admin (you, the operator) ─────────────────────────
var admin = app.MapGroup("/admin").AddEndpointFilter(async (ctx, next) =>
{
    var key = options.AdminApiKey;
    var given = ctx.HttpContext.Request.Headers["X-Admin-Key"].ToString();
    if (string.IsNullOrWhiteSpace(key)) return Results.Json(new { error = "admin_disabled" }, statusCode: 503);
    return Secrets.FixedTimeEquals(given, key) ? await next(ctx) : Results.Unauthorized();
});

admin.MapPost("/tenants", (CreateTenantRequest req, IConnectorStore store) =>
{
    var errors = InvoiceValidator.ValidateSeller(req.Seller);
    if (string.IsNullOrWhiteSpace(req.Name)) errors.Insert(0, "name is required.");
    if (req.Egs.InvoiceTypes is not ("1100" or "1000" or "0100")) errors.Add("egs.invoiceTypes must be 1100, 1000 or 0100.");
    if (errors.Count > 0) return Results.Json(new { error = "validation_failed", errors }, statusCode: 400);

    var apiKey = Secrets.NewApiKey();
    var tenant = new TenantRecord
    {
        Id = Guid.NewGuid().ToString("N")[..12],
        Name = req.Name,
        CreatedAtUtc = DateTime.UtcNow,
        ApiKeyHash = Secrets.HashApiKey(apiKey),
        ApiKeyHint = apiKey[..7] + "…",
        Environment = req.Environment,
        Seller = req.Seller,
        Egs = req.Egs,
    };
    store.SaveTenant(tenant);
    return Results.Created($"/admin/tenants/{tenant.Id}", new { tenant = TenantView.From(tenant), apiKey, note = "Store this API key now; it cannot be shown again." });
});

admin.MapGet("/tenants", (IConnectorStore store) => store.Tenants().OrderBy(t => t.CreatedAtUtc).Select(TenantView.From));

admin.MapGet("/tenants/{id}", (string id, IConnectorStore store) =>
    store.FindTenant(id) is { } t ? Results.Ok(new { tenant = TenantView.From(t), t.OnboardingLog }) : Results.NotFound());

admin.MapPost("/tenants/{id}/rotate-key", (string id, IConnectorStore store) =>
{
    if (store.FindTenant(id) is not { } t) return Results.NotFound();
    var apiKey = Secrets.NewApiKey();
    t.ApiKeyHash = Secrets.HashApiKey(apiKey);
    t.ApiKeyHint = apiKey[..7] + "…";
    store.SaveTenant(t);
    return Results.Ok(new { apiKey, note = "The previous key no longer works." });
});

// ───────────────────────── Client API (each business / POS) ─────────────────────────
var api = app.MapGroup("/api").AddEndpointFilter(async (ctx, next) =>
{
    var key = ctx.HttpContext.Request.Headers["X-Api-Key"].ToString();
    var store = ctx.HttpContext.RequestServices.GetRequiredService<IConnectorStore>();
    var tenant = string.IsNullOrEmpty(key) ? null : store.FindTenantByApiKeyHash(Secrets.HashApiKey(key));
    if (tenant == null) return Results.Unauthorized();
    ctx.HttpContext.Items["tenant"] = tenant;
    return await next(ctx);
});
static TenantRecord Me(HttpContext ctx) => (TenantRecord)ctx.Items["tenant"]!;

api.MapGet("/me", (HttpContext ctx) => TenantView.From(Me(ctx)));

api.MapPost("/onboarding", async (OnboardRequest req, HttpContext ctx, OnboardingService svc, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(req.Otp)) return Results.Json(new { error = "validation_failed", errors = new[] { "otp is required (from the Fatoora portal; the developer-portal sandbox uses a fixed test OTP)." } }, statusCode: 400);
    var result = await svc.OnboardAsync(Me(ctx), req.Otp.Trim(), ct);
    return Results.Json(result, statusCode: result.Success ? 200 : 502);
});

api.MapPost("/invoices", async (InvoiceInput input, HttpContext ctx, InvoiceService svc, CancellationToken ct) =>
{
    var record = await svc.IssueAsync(Me(ctx), input, ct);
    var code = record.Status switch { InvoiceStatus.Rejected => 422, InvoiceStatus.Failed => 502, InvoiceStatus.Pending => 202, _ => 201 };
    return Results.Json(InvoiceView.From(record), statusCode: code);
});

api.MapPost("/invoices/validate", (InvoiceInput input) =>
{
    var errors = InvoiceValidator.Validate(input);
    var totals = errors.Count == 0 ? InvoiceCalculator.Calculate(input) : null;
    return Results.Ok(new
    {
        valid = errors.Count == 0,
        errors,
        totals = totals == null ? null : new { totalExcludingVat = totals.TaxExclusiveTotal, vatTotal = totals.VatTotal, totalIncludingVat = totals.TaxInclusiveTotal }
    });
});

api.MapGet("/invoices", (HttpContext ctx, IConnectorStore store, InvoiceStatus? status, int? take) =>
    store.Invoices(Me(ctx).Id).Where(i => status == null || i.Status == status).Take(Math.Clamp(take ?? 50, 1, 500)).Select(InvoiceView.From));

api.MapGet("/invoices/{id}", (string id, HttpContext ctx, IConnectorStore store) =>
    store.FindInvoice(Me(ctx).Id, id) is { } r ? Results.Ok(InvoiceView.From(r)) : Results.NotFound());

api.MapGet("/invoices/{id}/xml", (string id, HttpContext ctx, IConnectorStore store) =>
{
    var t = Me(ctx);
    if (store.FindInvoice(t.Id, id) is not { } r) return Results.NotFound();
    var xml = store.ReadInvoiceXml(t.Id, r.Id, "cleared") ?? store.ReadInvoiceXml(t.Id, r.Id, "signed");
    return xml == null ? Results.NotFound() : Results.Text(xml, "application/xml; charset=utf-8");
});

api.MapGet("/invoices/{id}/verify", (string id, HttpContext ctx, IConnectorStore store) =>
{
    var t = Me(ctx);
    if (store.FindInvoice(t.Id, id) is not { } r) return Results.NotFound();
    var errors = InvoiceVerifier.Verify(store.ReadInvoiceXml(t.Id, r.Id, "signed") ?? "");
    return Results.Ok(new { valid = errors.Count == 0, errors });
});

api.MapPost("/invoices/{id}/retry", async (string id, HttpContext ctx, IConnectorStore store, InvoiceService svc, CancellationToken ct) =>
{
    var t = Me(ctx);
    if (store.FindInvoice(t.Id, id) is not { } r) return Results.NotFound();
    if (r.Status is not (InvoiceStatus.Pending or InvoiceStatus.Failed))
        return Results.Json(new { error = "conflict", message = $"Only Pending or Failed documents can be retried (this one is {r.Status})." }, statusCode: 409);
    await svc.SubmitAsync(t, r, ct);
    return Results.Ok(InvoiceView.From(r));
});

app.Run();

// ───────────────────────── Request / response shapes ─────────────────────────
public sealed record CreateTenantRequest(string Name, ZatcaEnvironment Environment, SellerInfo Seller, EgsUnitInfo Egs);
public sealed record OnboardRequest(string Otp);

public sealed record TenantView(string Id, string Name, ZatcaEnvironment Environment, string VatNumber, string SellerName,
    OnboardingStatus OnboardingStatus, string? OnboardingError, DateTime? OnboardedAtUtc, DateTime? CertificateExpiresUtc,
    long InvoicesIssued, string ApiKeyHint)
{
    public static TenantView From(TenantRecord t) => new(t.Id, t.Name, t.Environment, t.Seller.VatNumber, t.Seller.RegistrationName,
        t.OnboardingStatus, t.OnboardingError, t.OnboardedAtUtc, t.CertificateExpiresUtc, t.LastIcv, t.ApiKeyHint);
}

public sealed record InvoiceView(string Id, string InvoiceNumber, string Uuid, long Icv, InvoiceKind Kind, InvoiceCategory Category,
    string IssueDate, string IssueTime, InvoiceStatus Status, string? ZatcaStatus, decimal TotalExcludingVat, decimal VatTotal,
    decimal TotalIncludingVat, string InvoiceHash, string QrCode, IReadOnlyList<string> Warnings, IReadOnlyList<string> Errors,
    int Attempts, DateTime? NextAttemptUtc, DateTime CreatedAtUtc)
{
    public static InvoiceView From(InvoiceRecord r) => new(r.Id, r.InvoiceNumber, r.Uuid, r.Icv, r.Kind, r.Category,
        r.IssueDate.ToString("yyyy-MM-dd"), r.IssueTime.ToString("HH:mm:ss"), r.Status, r.ZatcaStatus, r.TotalExcludingVat, r.VatTotal,
        r.TotalIncludingVat, r.InvoiceHash, r.QrCode, r.Warnings, r.Errors, r.Attempts, r.NextAttemptUtc, r.CreatedAtUtc);
}
