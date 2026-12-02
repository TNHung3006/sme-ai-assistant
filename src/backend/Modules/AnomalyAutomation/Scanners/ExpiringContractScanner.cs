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
/// Scans Active contracts expiring within 30 / 15 / 7 days and drafts deterministic Vietnamese renewal emails.
/// </summary>
public sealed class ExpiringContractScanner : IAnomalyScanner
{
    private readonly ErpDbContext _erpDb;

    public ExpiringContractScanner(ErpDbContext erpDb)
    {
        ArgumentNullException.ThrowIfNull(erpDb);
        _erpDb = erpDb;
    }

    public string RuleCode => AnomalyRuleCodes.ContractExpiring;

    public async Task<IReadOnlyList<ScannedAnomalyCandidate>> ScanAsync(
        AnomalyScanContext context,
        CancellationToken ct = default)
    {
        var maxWindowDays = context.Rule.ThresholdValue >= 1m
            ? (int)Math.Round(context.Rule.ThresholdValue, MidpointRounding.AwayFromZero)
            : 30;

        var maxEndDate = context.LocalToday.AddDays(maxWindowDays);

        var contracts = await _erpDb.Contracts
            .AsNoTracking()
            .Where(c => c.TenantId == context.TenantId
                && c.Status == ContractStatuses.Active
                && c.EndDate >= context.LocalToday
                && c.EndDate <= maxEndDate)
            .OrderBy(c => c.EndDate)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        if (contracts.Count == 0)
        {
            return [];
        }

        var roles = ScannerTimeHelper.SplitRoles(context.Rule.VisibleRoles);
        if (roles.Count == 0)
        {
            roles = [WorkspaceRoles.Owner, WorkspaceRoles.Accountant];
        }

        var candidates = new List<ScannedAnomalyCandidate>();
        foreach (var contract in contracts)
        {
            var daysRemaining = contract.EndDate.DayNumber - context.LocalToday.DayNumber;
            if (daysRemaining < 0 || daysRemaining > maxWindowDays)
            {
                continue;
            }

            var (bucket, severity) = daysRemaining switch
            {
                <= 7 => ("7d", AnomalySeverity.Critical),
                <= 15 => ("15d", AnomalySeverity.Warning),
                _ => ("30d", AnomalySeverity.Info)
            };

            var dedupKey = $"{AnomalyRuleCodes.ContractExpiring}:{contract.Id:D}:{bucket}";
            var endDateFormatted = contract.EndDate.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);

            var title = $"Hợp đồng {contract.ContractNo} sắp hết hạn (còn {daysRemaining} ngày)";
            var description =
                $"Hợp đồng số {contract.ContractNo} ({contract.Title}) với đối tác {contract.CounterpartyName} " +
                $"sẽ hết hạn vào ngày {endDateFormatted} (còn {daysRemaining} ngày).";

            var emailSubject = $"[{context.TenantName}] Đề nghị gia hạn hợp đồng {contract.ContractNo} - {contract.Title}";
            var emailBody =
                $"Kính gửi {contract.CounterpartyName},\n\n" +
                $"Chúng tôi xin thông báo hợp đồng số {contract.ContractNo} ({contract.Title}) giữa {context.TenantName} và Quý đối tác " +
                $"sẽ hết hiệu lực vào ngày {endDateFormatted} (còn {daysRemaining} ngày).\n\n" +
                $"Kính mong Quý đối tác xem xét và phản hồi kế hoạch gia hạn để hai bên tiếp tục hợp tác thuận lợi.\n\n" +
                $"Trân trọng,\n{context.TenantName}";

            var payloadJson = JsonSerializer.Serialize(new
            {
                contractId = contract.Id,
                contractNo = contract.ContractNo,
                contractTitle = contract.Title,
                counterpartyName = contract.CounterpartyName,
                toEmail = contract.CounterpartyEmail,
                toName = contract.CounterpartyName,
                endDate = contract.EndDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                daysRemaining,
                subject = emailSubject,
                body = emailBody
            });

            var draftProposal = new CreateProposalRequest(
                context.TenantId,
                ActionTypes.SendContractRenewalEmail,
                $"Gửi email gia hạn hợp đồng {contract.ContractNo}",
                description,
                payloadJson,
                "AnomalyScanner");

            var metadataJson = JsonSerializer.Serialize(new
            {
                contractId = contract.Id,
                contractNo = contract.ContractNo,
                contractTitle = contract.Title,
                counterpartyName = contract.CounterpartyName,
                endDate = contract.EndDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                daysRemaining,
                bucket
            });

            candidates.Add(new ScannedAnomalyCandidate(
                AnomalyRuleCodes.ContractExpiring,
                dedupKey,
                severity,
                title,
                description,
                roles,
                ActionTypes.SendContractRenewalEmail,
                "Contract",
                contract.Id,
                metadataJson,
                draftProposal));
        }

        return candidates;
    }
}
