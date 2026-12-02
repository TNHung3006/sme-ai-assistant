using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SmeAssistant.Modules.AnomalyAutomation.Abstractions;
using SmeAssistant.Modules.AnomalyAutomation.Domain;
using SmeAssistant.Modules.ErpCore.Domain;
using SmeAssistant.Modules.ErpCore.Persistence;
using SmeAssistant.SharedKernel.Contracts;

namespace SmeAssistant.Modules.AnomalyAutomation.Scanners;

/// <summary>
/// Scans Unpaid/PartiallyPaid/Overdue invoices past due_date in tenant local time and drafts Vietnamese debt reminders.
/// </summary>
public sealed class OverdueInvoiceScanner : IAnomalyScanner
{
    private readonly ErpDbContext _erpDb;

    public OverdueInvoiceScanner(ErpDbContext erpDb)
    {
        ArgumentNullException.ThrowIfNull(erpDb);
        _erpDb = erpDb;
    }

    public string RuleCode => AnomalyRuleCodes.InvoiceOverdue;

    public async Task<IReadOnlyList<ScannedAnomalyCandidate>> ScanAsync(
        AnomalyScanContext context,
        CancellationToken ct = default)
    {
        var minDaysOverdue = context.Rule.ThresholdValue >= 1m
            ? (int)Math.Round(context.Rule.ThresholdValue, MidpointRounding.AwayFromZero)
            : Math.Max(1, ScannerTimeHelper.ReadConfigInt(context.Rule.ConfigJson, "minDaysOverdue", 1));

        var invoices = await _erpDb.Invoices
            .AsNoTracking()
            .Include(i => i.Customer)
            .Where(i => i.TenantId == context.TenantId
                && (i.Status == InvoiceStatuses.Unpaid
                    || i.Status == InvoiceStatuses.PartiallyPaid
                    || i.Status == InvoiceStatuses.Overdue)
                && i.TotalAmount > i.PaidAmount
                && i.DueDate < context.LocalToday)
            .OrderBy(i => i.DueDate)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        if (invoices.Count == 0)
        {
            return [];
        }

        var roles = ScannerTimeHelper.SplitRoles(context.Rule.VisibleRoles);
        if (roles.Count == 0)
        {
            roles = [WorkspaceRoles.Owner, WorkspaceRoles.Accountant];
        }

        var isoWeek = ScannerTimeHelper.FormatIsoWeekToken(context.LocalToday);
        var candidates = new List<ScannedAnomalyCandidate>();

        foreach (var invoice in invoices)
        {
            var daysOverdue = context.LocalToday.DayNumber - invoice.DueDate.DayNumber;
            if (daysOverdue < minDaysOverdue)
            {
                continue;
            }

            var remainingAmount = invoice.TotalAmount - invoice.PaidAmount;
            if (remainingAmount <= 0m)
            {
                continue;
            }

            var severity = daysOverdue >= 15 ? AnomalySeverity.Critical : AnomalySeverity.Warning;
            var dedupKey = $"{AnomalyRuleCodes.InvoiceOverdue}:{invoice.Id:D}:{isoWeek}";
            var dueDateFormatted = invoice.DueDate.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
            var remainingFormatted = remainingAmount.ToString("N0", CultureInfo.InvariantCulture);
            var customerName = invoice.Customer?.Name ?? "Quý khách hàng";

            var title = $"Hóa đơn {invoice.InvoiceNo} quá hạn {daysOverdue} ngày";
            var description =
                $"Hóa đơn số {invoice.InvoiceNo} của {customerName} quá hạn {daysOverdue} ngày " +
                $"(hạn {dueDateFormatted}), số tiền còn phải thu: {remainingFormatted} {context.CurrencyCode}.";

            var emailSubject = $"[{context.TenantName}] Nhắc thanh toán hóa đơn quá hạn {invoice.InvoiceNo}";
            var emailBody =
                $"Kính gửi {customerName},\n\n" +
                $"Theo đối chiếu công nợ tại {context.TenantName}, hóa đơn số {invoice.InvoiceNo} đến hạn thanh toán vào ngày {dueDateFormatted} " +
                $"hiện đã quá hạn {daysOverdue} ngày với số tiền còn lại là {remainingFormatted} {context.CurrencyCode}.\n\n" +
                $"Kính mong Quý khách hàng sắp xếp thanh toán trong thời gian sớm nhất hoặc phản hồi lại cho chúng tôi nếu đã thực hiện chuyển khoản.\n\n" +
                $"Trân trọng,\n{context.TenantName}";

            var payloadJson = JsonSerializer.Serialize(new
            {
                invoiceId = invoice.Id,
                invoiceNo = invoice.InvoiceNo,
                customerId = invoice.CustomerId,
                customerName,
                toEmail = invoice.Customer?.Email,
                toName = customerName,
                remainingAmount,
                dueDate = invoice.DueDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                daysOverdue,
                subject = emailSubject,
                body = emailBody
            });

            var draftProposal = new CreateProposalRequest(
                context.TenantId,
                ActionTypes.SendDebtReminderEmail,
                $"Nhắc nợ hóa đơn {invoice.InvoiceNo} ({remainingFormatted} {context.CurrencyCode})",
                description,
                payloadJson,
                "AnomalyScanner");

            var metadataJson = JsonSerializer.Serialize(new
            {
                invoiceId = invoice.Id,
                invoiceNo = invoice.InvoiceNo,
                customerId = invoice.CustomerId,
                customerName,
                dueDate = invoice.DueDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                daysOverdue,
                remainingAmount,
                isoWeek
            });

            candidates.Add(new ScannedAnomalyCandidate(
                AnomalyRuleCodes.InvoiceOverdue,
                dedupKey,
                severity,
                title,
                description,
                roles,
                ActionTypes.SendDebtReminderEmail,
                "Invoice",
                invoice.Id,
                metadataJson,
                draftProposal));
        }

        return candidates;
    }
}
