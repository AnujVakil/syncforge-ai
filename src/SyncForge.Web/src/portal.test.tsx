import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import type { ReactElement } from 'react';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { Dashboard } from './overview';
import { Partners } from './partners';
import { Studio } from './studio';
import { TransactionDetail, Transactions } from './transactions';
import { api } from './api';

const time = '2026-11-30T12:00:00Z';
const partner = { id: 'partner-1', name: 'Synthetic Supplier', code: 'DEMO-SUPPLIER', type: 'Supplier',
  active: true, contact: '', protocol: 'Rest', inputFormat: 'Json', outputFormat: 'Json', endpointKey: null,
  requiredFields: [], documentTypes: ['PurchaseOrder'] };
const transaction = { id: 'tx-1', partner: partner.name, partnerId: partner.id, type: 'PurchaseOrder',
  format: 'Json', status: 'ValidationFailed', businessId: 'DEMO-100', createdAt: time, attempts: 1 };
const emptyPage = { items: [], page: 1, size: 25, total: 0 };

function endpoint(resolver: (url: string, method: string) => unknown) {
  const fetchMock = vi.fn(async (url: string, options: RequestInit) => {
    const value = resolver(url, options.method ?? 'GET');
    return value instanceof Response ? value : Response.json(value);
  });
  vi.stubGlobal('fetch', fetchMock);
  return fetchMock;
}

function mount(ui: ReactElement, url = '/') {
  return render(<QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
    <MemoryRouter initialEntries={[url]}>{ui}</MemoryRouter>
  </QueryClientProvider>);
}

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('operations portal', () => {
  it('signals expired sessions and preserves caller cancellation', async () => {
    const fetchMock = endpoint(() => new Response(null, { status: 401 }));
    const expired = vi.fn();
    window.addEventListener('syncforge:session-expired', expired, { once: true });
    const cancel = new AbortController();
    await expect(api('/partners', undefined, 'GET', cancel.signal)).rejects.toMatchObject({ status: 401 });
    expect(expired).toHaveBeenCalledOnce();
    cancel.abort();
    expect(fetchMock.mock.calls[0][1].signal?.aborted).toBe(true);
  });
  it('shows live dashboard metrics and service health', async () => {
    endpoint(url => url.includes('/summary') ? { total: 42, successful: 35, failed: 3, pending: 4, successRate: 92.1,
      activePartners: 7, averageLatency: 255, retries: 2, awaitingApproval: 1 } :
      url.includes('/trends') ? { trends: [], documents: [], partners: [] } :
        url.includes('/health/storage') ? { blob: 'Ready', queue: 'Ready' } : url.includes('/health') ? { status: 'Healthy' } : emptyPage);
    mount(<Dashboard />);
    expect(await screen.findByText('42')).toBeTruthy();
    expect(await screen.findByText('92.1%')).toBeTruthy();
    expect(await screen.findByText('Healthy')).toBeTruthy();
  });

  it('filters analytics without loading overview-only queues', async () => {
    const fetchMock = endpoint(url => url.includes('/summary') ? { total: 4, successful: 4, failed: 0, pending: 0,
      successRate: 100, activePartners: 1, averageLatency: 14, retries: 0, awaitingApproval: 0, deliveryFailures: 0 } :
      url.includes('/trends') ? { trends: [], documents: [], partners: [] } :
        url.endsWith('/partners') ? [partner] : { status: 'Healthy', blob: 'Healthy', queue: 'Healthy' });
    mount(<Dashboard analytics />);
    fireEvent.change(screen.getByRole('combobox', { name: 'Reporting period' }), { target: { value: '7' } });
    await waitFor(() => expect(fetchMock.mock.calls.some(([url]) => url.includes('/summary?days=7'))).toBe(true));
    expect(fetchMock.mock.calls.some(([url]) => url.startsWith('/api/transactions?'))).toBe(false);
  });

  it('sends transaction filters to the API', async () => {
    const fetchMock = endpoint(url => url === '/api/partners' ? [partner] : emptyPage);
    mount(<Transactions mode="transactions" />);
    fireEvent.change(screen.getByLabelText('Status'), { target: { value: 'ValidationFailed' } });
    fireEvent.change(screen.getByLabelText('Search'), { target: { value: 'DEMO-100' } });
    await waitFor(() => expect(fetchMock.mock.calls.some(([url]) => url.includes('status=ValidationFailed') && url.includes('search=DEMO-100'))).toBe(true));
  });

  it('labels demo partners and gives admins access to onboarding', async () => {
    endpoint(() => [partner]);
    mount(<Partners admin />);
    expect(await screen.findByText('DEMO-SUPPLIER · Demo')).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: 'Onboard partner' }));
    expect(screen.getByLabelText('Company name')).toBeTruthy();
  });

  it('labels a rate-limited suggestion as rule-based and preserves the fallback reason', async () => {
    endpoint(url => url.endsWith('/mappings/suggest') ? {
      format: 'Json', fields: ['orderNumber'], profiles: [{ path: 'orderNumber', type: 'text' }],
      targets: ['orderId'], required: ['orderId'], suggestion: { provider: 'Rule-based', suggestions: [],
        missing: ['orderId'], ambiguous: [], warnings: [], fallbackReason: 'OpenAI rate-limited the request.' },
    } : url.endsWith('/assistant/status') ? { configuredProvider: 'OpenAI', state: 'rateLimited' } : []);
    mount(<Studio admin />);
    fireEvent.change(screen.getByLabelText('Sample content'), { target: { value: '{"orderNumber":"demo"}' } });
    fireEvent.click(screen.getByRole('button', { name: 'Inspect and suggest mappings' }));
    expect(await screen.findByText('OpenAI rate-limited the request.')).toBeTruthy();
    expect(screen.getByRole('heading', { name: 'Rule-based suggestions' })).toBeTruthy();
  });

  it('calls the approval endpoint for a mapping draft', async () => {
    let approved = false;
    endpoint((url, method) => {
      if (method === 'POST' && url === '/api/mappings/v1/approve') { approved = true; return {}; }
      if (url.startsWith('/api/mappings')) return [{ id: 'v1', partnerId: partner.id, type: 'PurchaseOrder', format: 'Json',
        state: approved ? 'Approved' : 'Draft', active: approved, rules: '[]', createdAt: time }];
      return [partner];
    });
    mount(<Studio admin />);
    fireEvent.click(await screen.findByRole('button', { name: 'Approve' }));
    expect(await screen.findByText('Active')).toBeTruthy();
  });

  it('shows actionable validation errors and diagnosis controls on failed transactions', async () => {
    endpoint(url => url.includes('/payload') ? new Response('{"orderId":"DEMO-100"}') : {
      transaction, correlationId: 'tx-1', timeline: [], attempts: [], diagnoses: [],
      issues: [{ code: 'field.required', field: 'lines', message: 'A value is required.' }],
    });
    mount(<Routes><Route path="/transactions/:id" element={<TransactionDetail />} /></Routes>, '/transactions/tx-1');
    expect(await screen.findByText('A value is required.')).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Request diagnosis' })).toBeTruthy();
  });

  it('displays structured service errors', async () => {
    endpoint(url => url === '/api/partners' ? [] : Response.json({ title: 'Temporary outage' }, { status: 503 }));
    mount(<Transactions mode="transactions" />);
    expect(await screen.findByRole('alert')).toBeTruthy();
    expect(screen.getByText('Temporary outage')).toBeTruthy();
  });
});
