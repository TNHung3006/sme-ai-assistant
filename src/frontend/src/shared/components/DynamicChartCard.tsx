import { useEffect, useMemo, useRef, useState } from 'react';
import * as echarts from 'echarts';
import { AlertTriangle, BarChart3 } from 'lucide-react';
import type { ChartSpecPayload, ChartType } from '../api/types';
import { formatNumber, formatVnd } from '../utils/format';

const ALLOWED_CHART_TYPES = new Set<ChartType>([
  'line',
  'bar',
  'stacked_bar',
  'pie',
  'area',
  'kpi',
]);

const PALETTE = ['#1d4ed8', '#0ea5e9', '#10b981', '#f59e0b', '#8b5cf6', '#ef4444'];

export interface DynamicChartCardProps {
  spec: ChartSpecPayload | null | undefined;
  className?: string;
}

function normalizeChartSpec(spec: ChartSpecPayload | null | undefined):
  | { valid: true; chartType: ChartType; spec: ChartSpecPayload }
  | { valid: false; reason: string } {
  if (!spec || typeof spec !== 'object') {
    return { valid: false, reason: 'Không có dữ liệu biểu đồ.' };
  }

  const normalizedType = String(spec.chartType ?? '').trim().toLowerCase() as ChartType;
  if (!ALLOWED_CHART_TYPES.has(normalizedType)) {
    return { valid: false, reason: 'Loại biểu đồ không được hỗ trợ.' };
  }

  if (typeof spec.title !== 'string' || !spec.title.trim()) {
    return { valid: false, reason: 'Thiếu tiêu đề biểu đồ.' };
  }

  if (!Array.isArray(spec.xAxis) || spec.xAxis.length === 0) {
    return { valid: false, reason: 'Thiếu nhãn trục X.' };
  }

  if (!Array.isArray(spec.series) || spec.series.length === 0) {
    return { valid: false, reason: 'Thiếu chuỗi dữ liệu biểu đồ.' };
  }

  for (const item of spec.series) {
    if (!item || typeof item.name !== 'string' || !item.name.trim()) {
      return { valid: false, reason: 'Chuỗi dữ liệu thiếu tên.' };
    }
    if (!Array.isArray(item.data) || item.data.length !== spec.xAxis.length) {
      return { valid: false, reason: 'Độ dài dữ liệu không khớp với trục X.' };
    }
    if (item.data.some((v) => typeof v !== 'number' || !Number.isFinite(v))) {
      return { valid: false, reason: 'Dữ liệu biểu đồ chứa giá trị không hợp lệ.' };
    }
  }

  return { valid: true, chartType: normalizedType, spec };
}

function formatMetricValue(value: number, unitFormat?: string | null): string {
  const unit = unitFormat?.trim() ?? '';
  if (unit.toUpperCase() === 'VND' || unit.toUpperCase() === 'VNĐ') {
    return formatVnd(value);
  }
  const formatted = formatNumber(value);
  return unit ? `${formatted} ${unit}` : formatted;
}

function buildEChartsOption(chartType: Exclude<ChartType, 'kpi'>, spec: ChartSpecPayload): echarts.EChartsOption {
  const unit = spec.unitFormat?.trim() ?? '';
  const valueFormatter = (val: unknown) =>
    typeof val === 'number' && Number.isFinite(val) ? formatMetricValue(val, unit) : String(val ?? '');

  if (chartType === 'pie') {
    const primary = spec.series[0];
    return {
      color: PALETTE,
      tooltip: {
        trigger: 'item',
        valueFormatter,
      },
      legend: {
        bottom: 0,
        type: 'scroll',
        textStyle: { fontSize: 12, color: '#475569' },
      },
      series: [
        {
          name: primary.name,
          type: 'pie',
          radius: ['40%', '68%'],
          center: ['50%', '45%'],
          itemStyle: { borderRadius: 6, borderColor: '#fff', borderWidth: 2 },
          label: { show: false },
          data: spec.xAxis.map((label, idx) => ({
            name: label,
            value: primary.data[idx],
          })),
        },
      ],
    };
  }

  const seriesConfig: echarts.SeriesOption[] = spec.series.map((item) => {
    if (chartType === 'line') {
      return {
        name: item.name,
        type: 'line',
        smooth: true,
        data: item.data,
      };
    }
    if (chartType === 'area') {
      return {
        name: item.name,
        type: 'line',
        smooth: true,
        areaStyle: { opacity: 0.2 },
        data: item.data,
      };
    }
    if (chartType === 'stacked_bar') {
      return {
        name: item.name,
        type: 'bar',
        stack: 'total',
        barMaxWidth: 36,
        data: item.data,
      };
    }
    return {
      name: item.name,
      type: 'bar',
      barMaxWidth: 36,
      data: item.data,
    };
  });

  return {
    color: PALETTE,
    tooltip: {
      trigger: 'axis',
      valueFormatter,
    },
    legend:
      spec.series.length > 1
        ? {
            bottom: 0,
            type: 'scroll',
            textStyle: { fontSize: 12, color: '#475569' },
          }
        : undefined,
    grid: {
      top: 16,
      left: 16,
      right: 16,
      bottom: spec.series.length > 1 ? 36 : 16,
      containLabel: true,
    },
    xAxis: {
      type: 'category',
      data: spec.xAxis,
      axisLabel: { color: '#64748b', fontSize: 11 },
      axisLine: { lineStyle: { color: '#cbd5e1' } },
    },
    yAxis: {
      type: 'value',
      axisLabel: {
        color: '#64748b',
        fontSize: 11,
        formatter: (value: number) => formatNumber(value),
      },
      splitLine: { lineStyle: { color: '#f1f5f9' } },
    },
    series: seriesConfig,
  };
}

/**
 * Defensive Apache ECharts + KPI card renderer for Copilot `chart` SSE payloads.
 */
export function DynamicChartCard({ spec, className = '' }: DynamicChartCardProps) {
  const validation = useMemo(() => normalizeChartSpec(spec), [spec]);
  const containerRef = useRef<HTMLDivElement | null>(null);
  const [renderFailed, setRenderFailed] = useState(false);

  useEffect(() => {
    setRenderFailed(false);
    if (!validation.valid || validation.chartType === 'kpi') {
      return;
    }

    const container = containerRef.current;
    if (!container) {
      return;
    }

    let chart: echarts.ECharts | null = null;
    try {
      chart = echarts.init(container);
      const option = buildEChartsOption(validation.chartType, validation.spec);
      chart.setOption(option);
    } catch {
      setRenderFailed(true);
      return;
    }

    const handleResize = () => {
      chart?.resize();
    };

    let resizeObserver: ResizeObserver | null = null;
    if (typeof ResizeObserver !== 'undefined') {
      resizeObserver = new ResizeObserver(handleResize);
      resizeObserver.observe(container);
    }
    window.addEventListener('resize', handleResize);

    return () => {
      window.removeEventListener('resize', handleResize);
      resizeObserver?.disconnect();
      chart?.dispose();
    };
  }, [validation]);

  if (!validation.valid) {
    return (
      <div
        className={`rounded-xl border border-amber-200 bg-amber-50 p-4 text-sm text-amber-800 ${className}`}
      >
        <div className="flex items-center gap-2 font-medium">
          <AlertTriangle className="h-4 w-4 shrink-0 text-amber-600" />
          <span>Không thể hiển thị biểu đồ: {validation.reason}</span>
        </div>
      </div>
    );
  }

  const { chartType, spec: validSpec } = validation;

  if (chartType === 'kpi') {
    return (
      <section className={`rounded-xl border border-slate-200 bg-white p-4 shadow-sm ${className}`}>
        <header className="mb-3 flex items-center justify-between gap-2">
          <h4 className="text-sm font-semibold text-slate-900">{validSpec.title}</h4>
          {validSpec.unitFormat && (
            <span className="rounded-full bg-slate-100 px-2 py-0.5 text-[11px] font-medium text-slate-600">
              {validSpec.unitFormat}
            </span>
          )}
        </header>
        <div className="grid gap-3 sm:grid-cols-2 lg:grid-cols-3">
          {validSpec.xAxis.map((label, idx) => (
            <div
              key={`${label}-${idx}`}
              className="rounded-lg border border-slate-100 bg-slate-50 p-3"
            >
              <div className="text-xs font-medium text-slate-500">{label}</div>
              {validSpec.series.length === 1 ? (
                <div className="mt-1 text-lg font-bold text-slate-900">
                  {formatMetricValue(validSpec.series[0].data[idx], validSpec.unitFormat)}
                </div>
              ) : (
                <div className="mt-1.5 space-y-1">
                  {validSpec.series.map((s) => (
                    <div key={s.name} className="flex items-baseline justify-between gap-2 text-xs">
                      <span className="text-slate-600">{s.name}:</span>
                      <span className="font-semibold text-slate-900">
                        {formatMetricValue(s.data[idx], validSpec.unitFormat)}
                      </span>
                    </div>
                  ))}
                </div>
              )}
            </div>
          ))}
        </div>
      </section>
    );
  }

  return (
    <section className={`rounded-xl border border-slate-200 bg-white p-4 shadow-sm ${className}`}>
      <header className="mb-3 flex items-center justify-between gap-2">
        <div className="flex items-center gap-2">
          <BarChart3 className="h-4 w-4 text-brand-600" />
          <h4 className="text-sm font-semibold text-slate-900">{validSpec.title}</h4>
        </div>
        {validSpec.unitFormat && (
          <span className="rounded-full bg-slate-100 px-2 py-0.5 text-[11px] font-medium text-slate-600">
            Đơn vị: {validSpec.unitFormat}
          </span>
        )}
      </header>
      {renderFailed ? (
        <div className="flex h-40 items-center justify-center rounded-lg border border-dashed border-slate-200 bg-slate-50 text-xs text-slate-500">
          Không thể khởi tạo khung vẽ biểu đồ trên trình duyệt hiện tại.
        </div>
      ) : (
        <div ref={containerRef} className="h-64 w-full" aria-label={validSpec.title} />
      )}
    </section>
  );
}
