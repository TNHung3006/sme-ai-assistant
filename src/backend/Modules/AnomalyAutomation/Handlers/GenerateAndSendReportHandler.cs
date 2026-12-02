using System.Globalization;
using System.Net.Mail;
using System.Text.Json;
using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using SmeAssistant.Modules.AnomalyAutomation.Abstractions;
using SmeAssistant.Modules.AnomalyAutomation.Domain;
using SmeAssistant.Modules.AnomalyAutomation.Services;
using SmeAssistant.Modules.ErpCore.Domain;
using SmeAssistant.Modules.ErpCore.Persistence;
using SmeAssistant.Modules.IdentityTenancy.Persistence;
using SmeAssistant.SharedKernel.Common;

namespace SmeAssistant.Modules.AnomalyAutomation.Handlers;

public sealed class GenerateAndSendReportHandler : IActionHandler
{
    private readonly IdentityDbContext _identityDb;
    private readonly ErpDbContext _erpDb;
    private readonly IEmailSender _emailSender;
    private readonly TimeProvider _timeProvider;

    static GenerateAndSendReportHandler()
    {
        QuestPDF.Settings.License = LicenseType.Community;
        QuestPDF.Settings.ThrowOnMissingTextGlyphs = false;
    }

    public GenerateAndSendReportHandler(
        IdentityDbContext identityDb,
        ErpDbContext erpDb,
        IEmailSender emailSender,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(identityDb);
        ArgumentNullException.ThrowIfNull(erpDb);
        ArgumentNullException.ThrowIfNull(emailSender);
        ArgumentNullException.ThrowIfNull(timeProvider);
        _identityDb = identityDb;
        _erpDb = erpDb;
        _emailSender = emailSender;
        _timeProvider = timeProvider;
    }

    public string ActionType => ActionTypes.GenerateAndSendReport;

    public async Task<Result<ActionExecutionOutcome>> ExecuteAsync(ActionHandlerContext context, CancellationToken ct = default)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(context.PayloadJson) ? "{}" : context.PayloadJson);
        }
        catch (JsonException)
        {
            return Result<ActionExecutionOutcome>.Failure("INVALID_PAYLOAD_JSON", "Proposal payload must be valid JSON.");
        }

        string reportType;
        string format;
        string? toEmail;
        string? toName;
        string? customSubject;
        string? customBody;
        int lookbackDays = 30;

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return Result<ActionExecutionOutcome>.Failure("INVALID_PAYLOAD_JSON", "Proposal payload must be a JSON object.");
            }

            var root = doc.RootElement;
            reportType = ProposalPayloadHelper.TryGetStringProperty(root, "reportType", "report_type") ?? "financial";
            format = (ProposalPayloadHelper.TryGetStringProperty(root, "format") ?? "xlsx").ToLowerInvariant();
            toEmail = ProposalPayloadHelper.TryGetStringProperty(root, "toEmail", "to_email", "recipientEmail", "recipient_email");
            toName = ProposalPayloadHelper.TryGetStringProperty(root, "toName", "to_name", "recipientName");
            customSubject = ProposalPayloadHelper.TryGetStringProperty(root, "subject");
            customBody = ProposalPayloadHelper.TryGetStringProperty(root, "body");
            if (ProposalPayloadHelper.TryGetDecimalProperty(root, out var parsedDays, "lookbackDays", "days") && parsedDays >= 1)
            {
                lookbackDays = (int)Math.Min(365, parsedDays);
            }
        }

        if (format is not ("xlsx" or "pdf"))
        {
            return Result<ActionExecutionOutcome>.Failure("INVALID_REPORT_FORMAT", "Report format must be 'xlsx' or 'pdf'.");
        }

        var tenant = await _identityDb.Tenants
            .AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == context.TenantId, ct)
            .ConfigureAwait(false);
        if (tenant is null)
        {
            return Result<ActionExecutionOutcome>.Failure("TENANT_NOT_FOUND", "Tenant was not found.");
        }

        if (string.IsNullOrWhiteSpace(toEmail) && context.ApprovedByUserId.HasValue)
        {
            toEmail = await _identityDb.Users
                .AsNoTracking()
                .Where(u => u.Id == context.ApprovedByUserId.Value)
                .Select(u => u.Email)
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);
        }

        toEmail ??= tenant.ReplyToEmail;
        if (string.IsNullOrWhiteSpace(toEmail) || !MailAddress.TryCreate(toEmail, out _))
        {
            return Result<ActionExecutionOutcome>.Failure("INVALID_EMAIL_PAYLOAD", "A valid recipient email address is required to send the report.");
        }

        var now = _timeProvider.GetUtcNow();
        var metrics = await LoadTenantMetricsAsync(context.TenantId, lookbackDays, now, ct).ConfigureAwait(false);
        var sanitizedReportType = SanitizeFileToken(reportType);

        EmailAttachment attachment;
        if (format == "xlsx")
        {
            var bytes = BuildExcelReport(tenant.Name, reportType, now, metrics);
            attachment = new EmailAttachment(
                $"bao-cao-{sanitizedReportType}-{now:yyyyMMdd}.xlsx",
                "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                bytes);
        }
        else
        {
            var bytes = BuildPdfReport(tenant.Name, reportType, now, metrics);
            attachment = new EmailAttachment(
                $"bao-cao-{sanitizedReportType}-{now:yyyyMMdd}.pdf",
                "application/pdf",
                bytes);
        }

        var fromDisplayName = $"{tenant.Name} (qua SME Assistant)";
        var subject = customSubject ?? $"[{tenant.Name}] Báo cáo {reportType} ({now:dd/MM/yyyy})";
        var body = customBody ??
            $"Xin gửi báo cáo {reportType} của {tenant.Name} (kỳ {lookbackDays} ngày).\n" +
            $"- Doanh thu: {metrics.TotalRevenue:N0} {tenant.CurrencyCode} ({metrics.OrderCount} đơn hàng)\n" +
            $"- Lợi nhuận gộp: {metrics.GrossProfit:N0} {tenant.CurrencyCode}\n" +
            $"- Công nợ phải thu: {metrics.TotalOutstandingAr:N0} {tenant.CurrencyCode} (Quá hạn: {metrics.OverdueInvoiceCount} hóa đơn)\n" +
            $"- Tồn kho: {metrics.InventoryRows.Count} dòng ({metrics.LowStockCount} sắp hết, {metrics.DeadStockRows.Count} tồn chậm 60 ngày).";

        var sendResult = await _emailSender.SendAsync(new EmailSendRequest(
            toEmail.Trim(),
            toName,
            subject,
            body,
            fromDisplayName,
            tenant.ReplyToEmail,
            IsHtml: false,
            Attachments: [attachment],
            IdempotencyKey: context.ExecutionIdempotencyKey), ct).ConfigureAwait(false);

        var resultJson = JsonSerializer.Serialize(new
        {
            messageId = sendResult.MessageId,
            toEmail = toEmail.Trim(),
            reportType,
            format,
            fileName = attachment.FileName,
            bytes = attachment.Content.Length,
            totalRevenue = metrics.TotalRevenue,
            outstandingAr = metrics.TotalOutstandingAr,
            deadStockCount = metrics.DeadStockRows.Count,
            sentAt = sendResult.SentAt,
            idempotencyKey = context.ExecutionIdempotencyKey
        });

        return Result<ActionExecutionOutcome>.Success(new ActionExecutionOutcome(
            sendResult.MessageId,
            resultJson));
    }

    private async Task<TenantReportMetrics> LoadTenantMetricsAsync(
        Guid tenantId,
        int lookbackDays,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var revenueCutoff = today.AddDays(-lookbackDays);
        var deadStockCutoff = today.AddDays(-60);

        return await _erpDb.ExecuteInTenantTransactionAsync(tenantId, async token =>
        {
            var orders = await _erpDb.SalesOrders
                .AsNoTracking()
                .Where(o => o.TenantId == tenantId
                    && o.OrderDate >= revenueCutoff
                    && (o.Status == SalesOrderStatuses.Confirmed || o.Status == SalesOrderStatuses.Completed))
                .Select(o => new { o.TotalAmount, o.TotalCost })
                .ToListAsync(token)
                .ConfigureAwait(false);

            var invoices = await _erpDb.Invoices
                .AsNoTracking()
                .Include(i => i.Customer)
                .Where(i => i.TenantId == tenantId
                    && (i.Status == InvoiceStatuses.Unpaid || i.Status == InvoiceStatuses.PartiallyPaid || i.Status == InvoiceStatuses.Overdue)
                    && i.TotalAmount > i.PaidAmount)
                .OrderBy(i => i.DueDate)
                .ToListAsync(token)
                .ConfigureAwait(false);

            var balances = await _erpDb.InventoryBalances
                .AsNoTracking()
                .Include(b => b.Product)
                .Include(b => b.Warehouse)
                .Where(b => b.TenantId == tenantId)
                .ToListAsync(token)
                .ConfigureAwait(false);

            var recentlySoldProductIds = await _erpDb.SalesOrderItems
                .AsNoTracking()
                .Where(i => i.TenantId == tenantId
                    && i.SalesOrder != null
                    && i.SalesOrder.OrderDate >= deadStockCutoff
                    && (i.SalesOrder.Status == SalesOrderStatuses.Confirmed || i.SalesOrder.Status == SalesOrderStatuses.Completed))
                .Select(i => i.ProductId)
                .Distinct()
                .ToListAsync(token)
                .ConfigureAwait(false);

            var recentlySoldSet = recentlySoldProductIds.ToHashSet();

            var inventoryRows = balances
                .Where(b => b.Product is not null && b.Warehouse is not null)
                .Select(b => new InventoryReportRow(
                    b.ProductId,
                    b.Warehouse!.Code,
                    b.Product!.Sku,
                    b.Product.Name,
                    b.QtyOnHand,
                    b.QtyReserved,
                    b.QtyOnHand - b.QtyReserved,
                    b.Product.ReorderPoint,
                    b.Product.CostPrice,
                    (b.QtyOnHand - b.QtyReserved) <= b.Product.ReorderPoint))
                .ToList();

            var deadStockRows = inventoryRows
                .Where(r => r.QtyOnHand > 0m && !recentlySoldSet.Contains(r.ProductId))
                .ToList();

            var arRows = invoices.Select(i => new ArReportRow(
                i.InvoiceNo,
                i.Customer?.Name ?? string.Empty,
                i.DueDate,
                i.TotalAmount - i.PaidAmount,
                i.DueDate < today ? today.DayNumber - i.DueDate.DayNumber : 0)).ToList();

            var totalRevenue = orders.Sum(o => o.TotalAmount);
            var totalCost = orders.Sum(o => o.TotalCost);

            return new TenantReportMetrics(
                orders.Count,
                totalRevenue,
                totalCost,
                totalRevenue - totalCost,
                arRows.Sum(a => a.Outstanding),
                arRows.Count(a => a.DaysOverdue > 0),
                inventoryRows.Count(r => r.IsLowStock),
                arRows,
                inventoryRows,
                deadStockRows);
        }, ct).ConfigureAwait(false);
    }

    private static byte[] BuildExcelReport(
        string tenantName,
        string reportType,
        DateTimeOffset generatedAt,
        TenantReportMetrics metrics)
    {
        using var workbook = new XLWorkbook();

        var summarySheet = workbook.Worksheets.Add("Tong quan");
        summarySheet.Cell(1, 1).Value = $"Báo cáo {reportType} - {tenantName}";
        summarySheet.Cell(2, 1).Value = $"Ngày xuất: {generatedAt:yyyy-MM-dd HH:mm} UTC";

        summarySheet.Cell(4, 1).Value = "Chỉ số";
        summarySheet.Cell(4, 2).Value = "Giá trị";
        summarySheet.Cell(5, 1).Value = "Số đơn hàng";
        summarySheet.Cell(5, 2).Value = metrics.OrderCount;
        summarySheet.Cell(6, 1).Value = "Tổng doanh thu";
        summarySheet.Cell(6, 2).Value = metrics.TotalRevenue;
        summarySheet.Cell(7, 1).Value = "Tổng giá vốn";
        summarySheet.Cell(7, 2).Value = metrics.TotalCost;
        summarySheet.Cell(8, 1).Value = "Lợi nhuận gộp";
        summarySheet.Cell(8, 2).Value = metrics.GrossProfit;
        summarySheet.Cell(9, 1).Value = "Tổng công nợ phải thu";
        summarySheet.Cell(9, 2).Value = metrics.TotalOutstandingAr;
        summarySheet.Cell(10, 1).Value = "Hóa đơn quá hạn";
        summarySheet.Cell(10, 2).Value = metrics.OverdueInvoiceCount;
        summarySheet.Cell(11, 1).Value = "SKU tồn kho thấp";
        summarySheet.Cell(11, 2).Value = metrics.LowStockCount;
        summarySheet.Cell(12, 1).Value = "SKU tồn chậm (60 ngày)";
        summarySheet.Cell(12, 2).Value = metrics.DeadStockRows.Count;

        var arSheet = workbook.Worksheets.Add("Cong no");
        arSheet.Cell(1, 1).Value = "Số hóa đơn";
        arSheet.Cell(1, 2).Value = "Khách hàng";
        arSheet.Cell(1, 3).Value = "Hạn thanh toán";
        arSheet.Cell(1, 4).Value = "Còn lại";
        arSheet.Cell(1, 5).Value = "Số ngày quá hạn";
        for (var i = 0; i < metrics.ArRows.Count; i++)
        {
            var row = metrics.ArRows[i];
            var r = i + 2;
            arSheet.Cell(r, 1).Value = row.InvoiceNo;
            arSheet.Cell(r, 2).Value = row.CustomerName;
            arSheet.Cell(r, 3).Value = row.DueDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            arSheet.Cell(r, 4).Value = row.Outstanding;
            arSheet.Cell(r, 5).Value = row.DaysOverdue;
        }

        var invSheet = workbook.Worksheets.Add("Ton kho & Ton cham");
        invSheet.Cell(1, 1).Value = "Kho";
        invSheet.Cell(1, 2).Value = "SKU";
        invSheet.Cell(1, 3).Value = "Sản phẩm";
        invSheet.Cell(1, 4).Value = "Tồn kho";
        invSheet.Cell(1, 5).Value = "Khả dụng";
        invSheet.Cell(1, 6).Value = "Tồn chậm 60 ngày";
        var deadSkus = metrics.DeadStockRows.Select(d => d.Sku).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < metrics.InventoryRows.Count; i++)
        {
            var row = metrics.InventoryRows[i];
            var r = i + 2;
            invSheet.Cell(r, 1).Value = row.WarehouseCode;
            invSheet.Cell(r, 2).Value = row.Sku;
            invSheet.Cell(r, 3).Value = row.ProductName;
            invSheet.Cell(r, 4).Value = row.QtyOnHand;
            invSheet.Cell(r, 5).Value = row.QtyAvailable;
            invSheet.Cell(r, 6).Value = deadSkus.Contains(row.Sku) ? "Yes" : "No";
        }

        using var ms = new MemoryStream();
        workbook.SaveAs(ms);
        return ms.ToArray();
    }

    private static byte[] BuildPdfReport(
        string tenantName,
        string reportType,
        DateTimeOffset generatedAt,
        TenantReportMetrics metrics)
    {
        var document = Document.Create(container =>
        {
            container.Page(page =>
            {
                page.Size(PageSizes.A4);
                page.Margin(24);
                page.DefaultTextStyle(x => x.FontSize(10));

                page.Header().Column(col =>
                {
                    col.Item().Text($"BÁO CÁO {reportType.ToUpperInvariant()} - {tenantName}").Bold().FontSize(14);
                    col.Item().Text($"Thời gian tạo: {generatedAt:yyyy-MM-dd HH:mm} UTC").FontSize(9).FontColor(Colors.Grey.Darken1);
                });

                page.Content().PaddingVertical(12).Column(col =>
                {
                    col.Spacing(10);

                    col.Item().Text("1. Tổng hợp chỉ số vận hành & tài chính").Bold().FontSize(11);
                    col.Item().Text($"- Số đơn hàng: {metrics.OrderCount} | Doanh thu: {metrics.TotalRevenue:N0} | Lợi nhuận gộp: {metrics.GrossProfit:N0}");
                    col.Item().Text($"- Công nợ phải thu: {metrics.TotalOutstandingAr:N0} (Quá hạn: {metrics.OverdueInvoiceCount} hóa đơn)");
                    col.Item().Text($"- Tồn kho: {metrics.InventoryRows.Count} dòng | Sắp hết: {metrics.LowStockCount} | Tồn chậm 60 ngày: {metrics.DeadStockRows.Count}");

                    col.Item().Text("2. Danh sách tồn kho & hàng tồn chậm").Bold().FontSize(11);
                    col.Item().Table(table =>
                    {
                        table.ColumnsDefinition(columns =>
                        {
                            columns.RelativeColumn(2);
                            columns.RelativeColumn(3);
                            columns.RelativeColumn(2);
                            columns.RelativeColumn(2);
                        });

                        table.Header(header =>
                        {
                            header.Cell().Text("SKU").Bold();
                            header.Cell().Text("Sản phẩm").Bold();
                            header.Cell().Text("Tồn kho").Bold();
                            header.Cell().Text("Tồn chậm").Bold();
                        });

                        var deadSkus = metrics.DeadStockRows.Select(d => d.Sku).ToHashSet(StringComparer.OrdinalIgnoreCase);
                        foreach (var row in metrics.InventoryRows.Take(50))
                        {
                            table.Cell().Text(row.Sku);
                            table.Cell().Text(row.ProductName);
                            table.Cell().Text(row.QtyOnHand.ToString("N2", CultureInfo.InvariantCulture));
                            table.Cell().Text(deadSkus.Contains(row.Sku) ? "DeadStock" : "Active");
                        }
                    });
                });
            });
        });

        return document.GeneratePdf();
    }

    private static string SanitizeFileToken(string raw)
    {
        var chars = raw.Trim().ToLowerInvariant()
            .Select(ch => char.IsLetterOrDigit(ch) ? ch : '-')
            .ToArray();
        var cleaned = new string(chars).Trim('-');
        return string.IsNullOrWhiteSpace(cleaned) ? "report" : cleaned;
    }

    private sealed record ArReportRow(
        string InvoiceNo,
        string CustomerName,
        DateOnly DueDate,
        decimal Outstanding,
        int DaysOverdue);

    private sealed record InventoryReportRow(
        Guid ProductId,
        string WarehouseCode,
        string Sku,
        string ProductName,
        decimal QtyOnHand,
        decimal QtyReserved,
        decimal QtyAvailable,
        decimal ReorderPoint,
        decimal CostPrice,
        bool IsLowStock);

    private sealed record TenantReportMetrics(
        int OrderCount,
        decimal TotalRevenue,
        decimal TotalCost,
        decimal GrossProfit,
        decimal TotalOutstandingAr,
        int OverdueInvoiceCount,
        int LowStockCount,
        IReadOnlyList<ArReportRow> ArRows,
        IReadOnlyList<InventoryReportRow> InventoryRows,
        IReadOnlyList<InventoryReportRow> DeadStockRows);
}
