import { useState } from 'react';
import { Check, ChevronDown, ChevronRight, Clock, Copy, Database, Table2 } from 'lucide-react';
import type { TableAndSqlPayload } from '../../shared/api/types';

export interface SqlVerificationPanelProps {
  tableAndSql: TableAndSqlPayload | null | undefined;
}

function formatCellValue(value: unknown): string {
  if (value === null || value === undefined) {
    return '—';
  }
  if (typeof value === 'number') {
    return new Intl.NumberFormat('vi-VN', { maximumFractionDigits: 2 }).format(value);
  }
  if (typeof value === 'boolean') {
    return value ? 'Có' : 'Không';
  }
  if (typeof value === 'object') {
    return JSON.stringify(value);
  }
  return String(value);
}

/**
 * Displays the executed Text-to-SQL query, execution metrics, truncation notice, and raw result table.
 */
export function SqlVerificationPanel({ tableAndSql }: SqlVerificationPanelProps) {
  const [sqlExpanded, setSqlExpanded] = useState(true);
  const [copied, setCopied] = useState(false);

  if (!tableAndSql) {
    return (
      <div className="rounded-xl border border-dashed border-slate-200 bg-slate-50 p-6 text-center text-xs text-slate-500">
        <Database className="mx-auto mb-2 h-6 w-6 text-slate-400" />
        Chưa có truy vấn SQL nào được thực thi cho lượt trả lời này.
      </div>
    );
  }

  const handleCopySql = async () => {
    try {
      await navigator.clipboard?.writeText(tableAndSql.sql);
      setCopied(true);
      setTimeout(() => setCopied(false), 1500);
    } catch {
      // Clipboard API may be unavailable in non-secure or test contexts
    }
  };

  return (
    <div className="space-y-3">
      <div className="flex flex-wrap items-center gap-2 text-xs">
        <span className="inline-flex items-center gap-1 rounded-full bg-slate-100 px-2.5 py-1 font-medium text-slate-700">
          <Clock className="h-3.5 w-3.5 text-slate-500" />
          {tableAndSql.latencyMs} ms
        </span>
        <span className="inline-flex items-center gap-1 rounded-full bg-brand-50 px-2.5 py-1 font-medium text-brand-700">
          <Table2 className="h-3.5 w-3.5" />
          {tableAndSql.rowCount} dòng
        </span>
        {tableAndSql.wasTruncated && (
          <span className="inline-flex items-center rounded-full bg-amber-100 px-2.5 py-1 font-semibold text-amber-800">
            Giới hạn 200 dòng (đã cắt bớt)
          </span>
        )}
      </div>

      <div className="overflow-hidden rounded-xl border border-slate-200 bg-white">
        <div className="flex items-center justify-between border-b border-slate-200 bg-slate-50 px-3 py-2">
          <button
            type="button"
            onClick={() => setSqlExpanded((prev) => !prev)}
            className="flex items-center gap-1.5 text-xs font-semibold text-slate-700 hover:text-slate-900"
          >
            {sqlExpanded ? (
              <ChevronDown className="h-3.5 w-3.5" />
            ) : (
              <ChevronRight className="h-3.5 w-3.5" />
            )}
            <span>Câu lệnh SQL đã chạy</span>
          </button>
          <button
            type="button"
            onClick={handleCopySql}
            className="inline-flex items-center gap-1 rounded-md px-2 py-1 text-[11px] font-medium text-slate-600 hover:bg-slate-200/70"
          >
            {copied ? <Check className="h-3 w-3 text-emerald-600" /> : <Copy className="h-3 w-3" />}
            <span>{copied ? 'Đã sao chép' : 'Sao chép'}</span>
          </button>
        </div>

        {sqlExpanded && (
          <pre className="max-h-48 overflow-x-auto bg-slate-900 p-3 font-mono text-[11px] leading-relaxed text-slate-100">
            <code>{tableAndSql.sql}</code>
          </pre>
        )}
      </div>

      <div className="overflow-hidden rounded-xl border border-slate-200 bg-white">
        <div className="border-b border-slate-200 bg-slate-50 px-3 py-2 text-xs font-semibold text-slate-700">
          Bảng dữ liệu thô kiểm chứng
        </div>
        {tableAndSql.columns.length === 0 || tableAndSql.rows.length === 0 ? (
          <div className="p-4 text-center text-xs text-slate-500">
            Truy vấn không trả về dòng dữ liệu nào.
          </div>
        ) : (
          <div className="max-h-72 overflow-auto">
            <table className="min-w-full divide-y divide-slate-200 text-left text-xs">
              <thead className="sticky top-0 bg-slate-50">
                <tr>
                  {tableAndSql.columns.map((col) => (
                    <th
                      key={col}
                      className="whitespace-nowrap px-3 py-2 font-semibold text-slate-700"
                    >
                      {col}
                    </th>
                  ))}
                </tr>
              </thead>
              <tbody className="divide-y divide-slate-100 bg-white">
                {tableAndSql.rows.map((row, rowIdx) => (
                  <tr key={rowIdx} className="hover:bg-slate-50">
                    {tableAndSql.columns.map((col) => (
                      <td
                        key={`${rowIdx}-${col}`}
                        className="whitespace-nowrap px-3 py-2 text-slate-700"
                      >
                        {formatCellValue(row[col])}
                      </td>
                    ))}
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        )}
      </div>
    </div>
  );
}
