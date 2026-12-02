import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { ImportWizardModal } from '../ImportWizardModal';
import type { ImportJobDto, ImportPreviewDto } from '../../../shared/api/types';

function makeJsonResponse(payload: unknown, status = 200): Response {
  return new Response(JSON.stringify(payload), {
    status,
    headers: { 'Content-Type': 'application/json' },
  });
}

describe('ImportWizardModal', () => {
  afterEach(() => {
    vi.restoreAllMocks();
  });

  it('completes 2-step preview, mapping adjustment, confirm, and polls until Completed', async () => {
    const user = userEvent.setup();

    const previewPayload: ImportPreviewDto = {
      jobId: '11111111-1111-1111-1111-111111111111',
      entityType: 'Orders',
      fileName: 'orders.xlsx',
      status: 'Previewed',
      detectedHeaders: ['MaDon', 'MaKH', 'MaSKU', 'SoLuong'],
      availableTargetFields: [
        { key: 'order_no', label: 'Mã đơn hàng', required: true },
        { key: 'customer_code', label: 'Mã khách hàng', required: true },
        { key: 'sku', label: 'Mã SKU', required: true },
        { key: 'qty', label: 'Số lượng', required: true },
      ],
      suggestedMapping: {
        order_no: 'MaDon',
        customer_code: 'MaKH',
        sku: 'MaSKU',
        qty: 'SoLuong',
      },
      totalRows: 3,
      validRows: 2,
      invalidRows: 1,
      sampleRows: [
        { MaDon: 'EXT-01', MaKH: 'KH-01', MaSKU: 'SKU-1', SoLuong: '2' },
      ],
      errors: [
        {
          rowNumber: 3,
          field: 'customer_code',
          code: 'CUSTOMER_NOT_FOUND',
          message: "Customer 'UNKNOWN' was not found.",
        },
      ],
      createdAt: '2026-12-02T10:00:00Z',
    };

    const processingJob: ImportJobDto = {
      id: previewPayload.jobId,
      tenantId: '22222222-2222-2222-2222-222222222222',
      entityType: 'Orders',
      fileName: 'orders.xlsx',
      status: 'Processing',
      columnMapping: previewPayload.suggestedMapping,
      totalRows: 3,
      insertedRows: 0,
      updatedRows: 0,
      failedRows: 0,
      errors: [],
      createdBy: null,
      createdAt: '2026-12-02T10:00:00Z',
      updatedAt: '2026-12-02T10:00:01Z',
    };

    const completedJob: ImportJobDto = {
      ...processingJob,
      status: 'Completed',
      insertedRows: 2,
      updatedRows: 0,
      failedRows: 1,
      errors: previewPayload.errors,
      updatedAt: '2026-12-02T10:00:02Z',
    };

    const fetchMock = vi
      .spyOn(globalThis, 'fetch')
      .mockResolvedValueOnce(makeJsonResponse(previewPayload))
      .mockResolvedValueOnce(makeJsonResponse(processingJob))
      .mockResolvedValueOnce(makeJsonResponse(completedJob));

    const onCompleted = vi.fn();

    render(
      <ImportWizardModal
        isOpen={true}
        onClose={vi.fn()}
        allowedEntityTypes={['Orders', 'Invoices']}
        defaultEntityType="Orders"
        pollIntervalMs={10}
        onCompleted={onCompleted}
      />,
    );

    const fileInput = screen.getByLabelText(/Tệp/i) as HTMLInputElement;
    const file = new File(['dummy'], 'orders.xlsx', {
      type: 'application/vnd.openxmlformats-officedocument.spreadsheetml.sheet',
    });
    await user.upload(fileInput, file);

    await user.click(screen.getByRole('button', { name: /Tải lên & Kiểm tra/i }));

    expect(await screen.findByText('CUSTOMER_NOT_FOUND')).toBeInTheDocument();
    expect(screen.getByText('EXT-01')).toBeInTheDocument();
    expect(screen.getByText('Tổng số dòng').parentElement).toHaveTextContent('3');

    const orderNoSelect = screen.getByLabelText(/Mã đơn hàng/i);
    await user.selectOptions(orderNoSelect, 'MaDon');

    const confirmBtn = screen.getByRole('button', { name: /Xác nhận Import/i });
    expect(confirmBtn).toBeEnabled();
    await user.click(confirmBtn);

    await waitFor(() => {
      expect(screen.getByText(/Hoàn tất Import dữ liệu/i)).toBeInTheDocument();
    });

    expect(onCompleted).toHaveBeenCalledWith(completedJob);
    expect(fetchMock).toHaveBeenCalledTimes(3);
    expect(fetchMock.mock.calls[0]?.[0]).toBe('/api/v1/erp/imports/preview');
    expect(fetchMock.mock.calls[1]?.[0]).toBe(`/api/v1/erp/imports/${previewPayload.jobId}/confirm`);
    expect(JSON.parse(String(fetchMock.mock.calls[1]?.[1]?.body))).toEqual({
      columnMapping: previewPayload.suggestedMapping,
    });
    expect(fetchMock.mock.calls[2]?.[0]).toBe(`/api/v1/erp/imports/${previewPayload.jobId}`);
  });

  it('displays translated Vietnamese error when preview fails with COST_PRICE_FORBIDDEN', async () => {
    const user = userEvent.setup();

    vi.spyOn(globalThis, 'fetch').mockResolvedValueOnce(
      makeJsonResponse(
        {
          code: 'COST_PRICE_FORBIDDEN',
          message: 'Only Owner can import product cost_price.',
        },
        403,
      ),
    );

    render(
      <ImportWizardModal
        isOpen={true}
        onClose={vi.fn()}
        allowedEntityTypes={['Products', 'Inventory']}
        defaultEntityType="Products"
      />,
    );

    const fileInput = screen.getByLabelText(/Tệp/i) as HTMLInputElement;
    const file = new File(['sku,cost_price\nS1,1000'], 'products.csv', { type: 'text/csv' });
    await user.upload(fileInput, file);

    await user.click(screen.getByRole('button', { name: /Tải lên & Kiểm tra/i }));

    expect(
      await screen.findByText(/Chỉ Chủ doanh nghiệp \(Owner\) mới được phép nhập cột Giá vốn/i),
    ).toBeInTheDocument();
  });
});
