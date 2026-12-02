import React, { useEffect, useState } from 'react';
import { useMutation, useQuery } from '@tanstack/react-query';
import { CheckCircle2, FileCheck2, Sparkles } from 'lucide-react';
import { useAuth } from '../../app/AuthContext';
import { apiClient, ApiError } from '../../shared/api/apiClient';
import type {
  ContractDto,
  ContractMetadataSuggestion,
  CounterpartyType,
  CreateContractRequest,
  DocumentDto,
} from '../../shared/api/types';

export interface ContractSuggestionBannerProps {
  document: DocumentDto;
  onSaved?: (contract: ContractDto) => void;
}

/**
 * Displays extracted contract metadata for Ready Contract documents to Owner and Accountant
 * and lets them save it into the ERP Contracts table with one click.
 */
export function ContractSuggestionBanner({ document, onSaved }: ContractSuggestionBannerProps) {
  const { role } = useAuth();
  const isEligible =
    (role === 'Owner' || role === 'Accountant') &&
    document.status === 'Ready' &&
    document.docType === 'Contract';

  const suggestionQuery = useQuery({
    queryKey: ['documents', document.id, 'contract-suggestion'],
    queryFn: () =>
      apiClient.get<ContractMetadataSuggestion>(
        `/api/v1/documents/${document.id}/contract-suggestion`,
      ),
    enabled: isEligible,
  });

  const [contractNo, setContractNo] = useState('');
  const [title, setTitle] = useState(document.title);
  const [counterpartyType, setCounterpartyType] = useState<CounterpartyType>('Customer');
  const [counterpartyName, setCounterpartyName] = useState('');
  const [counterpartyEmail, setCounterpartyEmail] = useState('');
  const [startDate, setStartDate] = useState('');
  const [endDate, setEndDate] = useState('');
  const [contractValue, setContractValue] = useState('0');
  const [savedContract, setSavedContract] = useState<ContractDto | null>(null);
  const [formError, setFormError] = useState<string | null>(null);

  useEffect(() => {
    const s = suggestionQuery.data;
    if (!s) return;
    setContractNo(s.contractNo ?? '');
    setTitle(s.title ?? document.title);
    setCounterpartyName(s.counterpartyName ?? '');
    setCounterpartyEmail(s.counterpartyEmail ?? '');
    setStartDate(s.startDate ?? '');
    setEndDate(s.endDate ?? '');
    setContractValue(
      s.contractValue !== null && s.contractValue !== undefined ? String(s.contractValue) : '0',
    );
  }, [suggestionQuery.data, document.title]);

  const saveMutation = useMutation({
    mutationFn: (payload: CreateContractRequest) =>
      apiClient.post<ContractDto>('/api/v1/erp/contracts', payload),
    onSuccess: (created) => {
      setSavedContract(created);
      setFormError(null);
      onSaved?.(created);
    },
    onError: (err) => {
      setFormError(err instanceof ApiError ? err.message : 'Không thể lưu hợp đồng vào ERP.');
    },
  });

  if (!isEligible) {
    return null;
  }

  if (suggestionQuery.isLoading) {
    return (
      <div className="mt-3 rounded-xl border border-indigo-100 bg-indigo-50/50 px-4 py-3 text-xs text-indigo-700">
        Đang trích xuất gợi ý thông tin hợp đồng...
      </div>
    );
  }

  if (suggestionQuery.isError) {
    return (
      <div className="mt-3 rounded-xl border border-slate-200 bg-slate-50 px-4 py-2.5 text-xs text-slate-600">
        Không thể trích xuất gợi ý hợp đồng tự động cho tài liệu này.
      </div>
    );
  }

  if (savedContract) {
    return (
      <div className="mt-3 flex items-center gap-2 rounded-xl border border-emerald-200 bg-emerald-50 px-4 py-3 text-sm font-medium text-emerald-800">
        <CheckCircle2 className="h-4 w-4 shrink-0 text-emerald-600" />
        <span>
          Đã lưu hợp đồng <strong>{savedContract.contractNo}</strong> vào ERP thành công.
        </span>
      </div>
    );
  }

  const handleSave = (e: React.FormEvent) => {
    e.preventDefault();
    setFormError(null);

    if (!contractNo.trim() || !title.trim() || !counterpartyName.trim() || !startDate || !endDate) {
      setFormError('Vui lòng nhập đầy đủ Số hợp đồng, Tiêu đề, Đối tác, Ngày bắt đầu và Ngày kết thúc.');
      return;
    }

    const numericValue = Number(contractValue);
    if (Number.isNaN(numericValue) || numericValue < 0) {
      setFormError('Giá trị hợp đồng phải là số không âm.');
      return;
    }

    saveMutation.mutate({
      contractNo: contractNo.trim(),
      title: title.trim(),
      counterpartyType,
      counterpartyName: counterpartyName.trim(),
      counterpartyEmail: counterpartyEmail.trim() || null,
      startDate,
      endDate,
      contractValue: numericValue,
      documentId: document.id,
    });
  };

  return (
    <form
      onSubmit={handleSave}
      className="mt-3 rounded-xl border border-indigo-200 bg-indigo-50/60 p-4"
    >
      <div className="flex flex-wrap items-center justify-between gap-2">
        <div className="flex items-center gap-2 text-xs font-semibold uppercase tracking-wide text-indigo-800">
          <Sparkles className="h-4 w-4 text-indigo-600" />
          <span>Gợi ý tạo nhanh Hợp đồng ERP từ tài liệu</span>
        </div>
        <button
          type="submit"
          disabled={saveMutation.isPending}
          className="inline-flex items-center gap-1.5 rounded-lg bg-indigo-600 px-3 py-1.5 text-xs font-semibold text-white hover:bg-indigo-700 disabled:opacity-50"
        >
          <FileCheck2 className="h-3.5 w-3.5" />
          {saveMutation.isPending ? 'Đang lưu...' : 'Lưu thành Hợp đồng'}
        </button>
      </div>

      {formError && (
        <div className="mt-2 rounded-lg border border-red-200 bg-red-50 px-3 py-2 text-xs text-red-700">
          {formError}
        </div>
      )}

      <div className="mt-3 grid grid-cols-1 gap-2.5 sm:grid-cols-2 lg:grid-cols-4">
        <label className="block text-xs text-slate-700">
          <span className="font-medium">Số hợp đồng</span>
          <input
            type="text"
            value={contractNo}
            onChange={(e) => setContractNo(e.target.value)}
            placeholder="HD-2026-001"
            className="mt-1 w-full rounded-lg border border-indigo-200 bg-white px-2.5 py-1.5 text-xs focus:border-indigo-500 focus:outline-none"
          />
        </label>

        <label className="block text-xs text-slate-700">
          <span className="font-medium">Tên hợp đồng</span>
          <input
            type="text"
            value={title}
            onChange={(e) => setTitle(e.target.value)}
            className="mt-1 w-full rounded-lg border border-indigo-200 bg-white px-2.5 py-1.5 text-xs focus:border-indigo-500 focus:outline-none"
          />
        </label>

        <label className="block text-xs text-slate-700">
          <span className="font-medium">Loại đối tác</span>
          <select
            value={counterpartyType}
            onChange={(e) => setCounterpartyType(e.target.value as CounterpartyType)}
            className="mt-1 w-full rounded-lg border border-indigo-200 bg-white px-2.5 py-1.5 text-xs focus:border-indigo-500 focus:outline-none"
          >
            <option value="Customer">Khách hàng</option>
            <option value="Supplier">Nhà cung cấp</option>
            <option value="Partner">Đối tác</option>
          </select>
        </label>

        <label className="block text-xs text-slate-700">
          <span className="font-medium">Tên đối tác</span>
          <input
            type="text"
            value={counterpartyName}
            onChange={(e) => setCounterpartyName(e.target.value)}
            placeholder="Công ty đối tác"
            className="mt-1 w-full rounded-lg border border-indigo-200 bg-white px-2.5 py-1.5 text-xs focus:border-indigo-500 focus:outline-none"
          />
        </label>

        <label className="block text-xs text-slate-700">
          <span className="font-medium">Email đối tác</span>
          <input
            type="email"
            value={counterpartyEmail}
            onChange={(e) => setCounterpartyEmail(e.target.value)}
            placeholder="email@doitac.vn"
            className="mt-1 w-full rounded-lg border border-indigo-200 bg-white px-2.5 py-1.5 text-xs focus:border-indigo-500 focus:outline-none"
          />
        </label>

        <label className="block text-xs text-slate-700">
          <span className="font-medium">Ngày bắt đầu</span>
          <input
            type="date"
            value={startDate}
            onChange={(e) => setStartDate(e.target.value)}
            className="mt-1 w-full rounded-lg border border-indigo-200 bg-white px-2.5 py-1.5 text-xs focus:border-indigo-500 focus:outline-none"
          />
        </label>

        <label className="block text-xs text-slate-700">
          <span className="font-medium">Ngày kết thúc</span>
          <input
            type="date"
            value={endDate}
            onChange={(e) => setEndDate(e.target.value)}
            className="mt-1 w-full rounded-lg border border-indigo-200 bg-white px-2.5 py-1.5 text-xs focus:border-indigo-500 focus:outline-none"
          />
        </label>

        <label className="block text-xs text-slate-700">
          <span className="font-medium">Giá trị hợp đồng (VNĐ)</span>
          <input
            type="number"
            min={0}
            value={contractValue}
            onChange={(e) => setContractValue(e.target.value)}
            className="mt-1 w-full rounded-lg border border-indigo-200 bg-white px-2.5 py-1.5 text-xs focus:border-indigo-500 focus:outline-none"
          />
        </label>
      </div>
    </form>
  );
}
