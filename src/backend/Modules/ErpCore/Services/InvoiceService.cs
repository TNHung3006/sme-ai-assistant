using Microsoft.EntityFrameworkCore;
using SmeAssistant.Modules.ErpCore.Contracts;
using SmeAssistant.Modules.ErpCore.Domain;
using SmeAssistant.Modules.ErpCore.Persistence;
using SmeAssistant.SharedKernel.Common;
using SmeAssistant.SharedKernel.Contracts;
using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Modules.ErpCore.Services;

public interface IInvoiceService
{
    Task<Result<IReadOnlyList<InvoiceDto>>> ListInvoicesAsync(CancellationToken ct = default);
    Task<Result<InvoiceDto>> GetInvoiceAsync(Guid invoiceId, CancellationToken ct = default);
    Task<Result<InvoiceDto>> RecordPaymentAsync(Guid invoiceId, RecordInvoicePaymentRequest request, CancellationToken ct = default);
}

public sealed class InvoiceService : IInvoiceService
{
    private readonly ErpDbContext _db;
    private readonly ITenantContext _tenantContext;
    private readonly TimeProvider _timeProvider;
    private readonly IAuditWriter _auditWriter;

    public InvoiceService(
        ErpDbContext db,
        ITenantContext tenantContext,
        TimeProvider timeProvider,
        IAuditWriter auditWriter)
    {
        _db = db;
        _tenantContext = tenantContext;
        _timeProvider = timeProvider;
        _auditWriter = auditWriter;
    }

    public async Task<Result<IReadOnlyList<InvoiceDto>>> ListInvoicesAsync(CancellationToken ct = default)
    {
        if (!ErpServiceHelpers.TryGetTenant(_tenantContext, out var tenantId, out var role))
        {
            return Result<IReadOnlyList<InvoiceDto>>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        if (!CanAccessInvoices(role))
        {
            return Result<IReadOnlyList<InvoiceDto>>.Failure("FORBIDDEN_ROLE", "Only Owner or Accountant can access invoices.");
        }

        var invoices = await _db.ExecuteInTenantTransactionAsync(tenantId, token =>
            _db.Invoices
                .AsNoTracking()
                .Include(i => i.Customer)
                .Where(i => i.TenantId == tenantId)
                .OrderByDescending(i => i.IssueDate)
                .ThenByDescending(i => i.CreatedAt)
                .ToListAsync(token), ct).ConfigureAwait(false);

        IReadOnlyList<InvoiceDto> dtos = invoices.Select(MapInvoice).ToList();
        return Result<IReadOnlyList<InvoiceDto>>.Success(dtos);
    }

    public async Task<Result<InvoiceDto>> GetInvoiceAsync(Guid invoiceId, CancellationToken ct = default)
    {
        if (!ErpServiceHelpers.TryGetTenant(_tenantContext, out var tenantId, out var role))
        {
            return Result<InvoiceDto>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        if (!CanAccessInvoices(role))
        {
            return Result<InvoiceDto>.Failure("FORBIDDEN_ROLE", "Only Owner or Accountant can access invoices.");
        }

        var invoice = await _db.ExecuteInTenantTransactionAsync(tenantId, token =>
            _db.Invoices
                .AsNoTracking()
                .Include(i => i.Customer)
                .FirstOrDefaultAsync(i => i.Id == invoiceId && i.TenantId == tenantId, token), ct).ConfigureAwait(false);

        return invoice is null
            ? Result<InvoiceDto>.Failure("INVOICE_NOT_FOUND", "Invoice was not found.")
            : Result<InvoiceDto>.Success(MapInvoice(invoice));
    }

    public async Task<Result<InvoiceDto>> RecordPaymentAsync(
        Guid invoiceId,
        RecordInvoicePaymentRequest request,
        CancellationToken ct = default)
    {
        if (!ErpServiceHelpers.TryGetTenant(_tenantContext, out var tenantId, out var role))
        {
            return Result<InvoiceDto>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        if (!CanAccessInvoices(role))
        {
            return Result<InvoiceDto>.Failure("FORBIDDEN_ROLE", "Only Owner or Accountant can record invoice payments.");
        }

        if (request.Amount <= 0m)
        {
            return Result<InvoiceDto>.Failure("INVALID_PAYMENT_AMOUNT", "Payment amount must be greater than zero.");
        }

        var paymentAmount = ErpServiceHelpers.RoundMoney(request.Amount);
        if (paymentAmount <= 0m)
        {
            return Result<InvoiceDto>.Failure("INVALID_PAYMENT_AMOUNT", "Payment amount must be greater than zero.");
        }

        var now = _timeProvider.GetUtcNow();

        var updated = await ErpServiceHelpers.ExecuteWithConcurrencyRetryAsync(_db, tenantId, async token =>
        {
            var invoice = await _db.Invoices
                .Include(i => i.Customer)
                .FirstOrDefaultAsync(i => i.Id == invoiceId && i.TenantId == tenantId, token)
                .ConfigureAwait(false);

            if (invoice is null)
            {
                return Result<Invoice>.Failure("INVOICE_NOT_FOUND", "Invoice was not found.");
            }

            if (string.Equals(invoice.Status, InvoiceStatuses.Cancelled, StringComparison.Ordinal))
            {
                return Result<Invoice>.Failure("INVOICE_CANCELLED", "Cannot record payment on a cancelled invoice.");
            }

            if (string.Equals(invoice.Status, InvoiceStatuses.Paid, StringComparison.Ordinal))
            {
                return Result<Invoice>.Failure("INVOICE_ALREADY_PAID", "Invoice is already fully paid.");
            }

            var newPaidAmount = invoice.PaidAmount + paymentAmount;
            if (newPaidAmount > invoice.TotalAmount)
            {
                return Result<Invoice>.Failure("PAYMENT_EXCEEDS_BALANCE", "Payment amount exceeds remaining invoice balance.");
            }

            invoice.PaidAmount = newPaidAmount;
            invoice.Status = newPaidAmount >= invoice.TotalAmount
                ? InvoiceStatuses.Paid
                : InvoiceStatuses.PartiallyPaid;
            invoice.Version += 1L;
            invoice.UpdatedAt = now;

            await _db.SaveChangesAsync(token).ConfigureAwait(false);
            return Result<Invoice>.Success(invoice);
        }, maxAttempts: 12, retryOnUniqueViolation: false, ct).ConfigureAwait(false);

        if (updated.IsFailure || updated.Value is null)
        {
            return Result<InvoiceDto>.Failure(updated.ErrorCode!, updated.ErrorMessage!);
        }

        await ErpServiceHelpers.WriteAuditAsync(
            _auditWriter,
            tenantId,
            _tenantContext.UserId,
            "Invoice.PaymentRecorded",
            "Invoice",
            updated.Value.Id,
            new
            {
                updated.Value.Id,
                updated.Value.InvoiceNo,
                PaymentAmount = paymentAmount,
                updated.Value.PaidAmount,
                updated.Value.Status,
                Notes = ErpServiceHelpers.NormalizeOptional(request.Notes)
            },
            now,
            ct).ConfigureAwait(false);

        return Result<InvoiceDto>.Success(MapInvoice(updated.Value));
    }

    private static bool CanAccessInvoices(string role)
        => ErpServiceHelpers.IsAnyRole(role, WorkspaceRoles.Owner, WorkspaceRoles.Accountant);

    private static InvoiceDto MapInvoice(Invoice i)
        => new(
            i.Id,
            i.TenantId,
            i.InvoiceNo,
            i.SalesOrderId,
            i.CustomerId,
            i.Customer?.Code ?? string.Empty,
            i.Customer?.Name ?? string.Empty,
            i.IssueDate,
            i.DueDate,
            i.TotalAmount,
            i.PaidAmount,
            Math.Max(0m, i.TotalAmount - i.PaidAmount),
            i.Status,
            i.Origin,
            i.ExternalRefId,
            i.CreatedAt,
            i.UpdatedAt);
}
