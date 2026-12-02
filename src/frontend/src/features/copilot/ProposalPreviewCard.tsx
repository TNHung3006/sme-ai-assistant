import { ArrowRight, CheckCircle2, ClipboardCheck } from 'lucide-react';
import { useNavigate } from 'react-router-dom';
import type { ProposalPayload } from '../../shared/api/types';

export interface ProposalPreviewCardProps {
  proposal: ProposalPayload;
}

const ACTION_TYPE_LABELS: Record<string, string> = {
  CreatePurchaseRequest: 'Đề xuất tạo phiếu mua hàng',
  SendDebtReminderEmail: 'Đề xuất gửi email nhắc nợ',
  SendContractRenewalEmail: 'Đề xuất gửi email gia hạn hợp đồng',
  GenerateAndSendReport: 'Đề xuất tạo & gửi báo cáo',
};

const PROPOSAL_STATUS_LABELS: Record<string, string> = {
  PendingApproval: 'Chờ phê duyệt',
  Approved: 'Đã phê duyệt',
  Rejected: 'Đã từ chối',
  Executed: 'Đã thực thi',
};

/**
 * Inline Human-in-the-Loop proposal preview card rendered inside AI Copilot replies.
 */
export function ProposalPreviewCard({ proposal }: ProposalPreviewCardProps) {
  const navigate = useNavigate();

  const actionLabel = ACTION_TYPE_LABELS[proposal.actionType] ?? proposal.actionType;
  const statusLabel = PROPOSAL_STATUS_LABELS[proposal.status] ?? proposal.status;

  return (
    <div className="rounded-xl border border-brand-200 bg-brand-50/70 p-4">
      <div className="flex flex-wrap items-start justify-between gap-2">
        <div className="flex items-center gap-2 text-xs font-semibold text-brand-700">
          <ClipboardCheck className="h-4 w-4 shrink-0" />
          <span>{actionLabel}</span>
        </div>
        <span className="inline-flex items-center gap-1 rounded-full bg-amber-100 px-2.5 py-0.5 text-[11px] font-semibold text-amber-800">
          <CheckCircle2 className="h-3 w-3" />
          {statusLabel}
        </span>
      </div>

      <h4 className="mt-2 text-sm font-bold text-slate-900">{proposal.title}</h4>
      <p className="mt-1 text-xs leading-relaxed text-slate-700">{proposal.summary}</p>

      <div className="mt-3 flex justify-end">
        <button
          type="button"
          onClick={() => navigate(`/approvals?highlight=${encodeURIComponent(proposal.proposalId)}`)}
          className="inline-flex items-center gap-1.5 rounded-lg bg-brand-600 px-3.5 py-1.5 text-xs font-semibold text-white transition hover:bg-brand-700"
        >
          <span>Xem &amp; Duyệt ngay</span>
          <ArrowRight className="h-3.5 w-3.5" />
        </button>
      </div>
    </div>
  );
}
