/// <reference types="vite/client" />
import { useQuery } from '@tanstack/react-query';

export type Partner = {
  id: string; code: string; name: string; type: string; contact: string; active: boolean;
  inputFormat: string | null; outputFormat: string; protocol: string; documentTypes: string[];
  endpointKey: string | null; requiredFields: string[];
};
export type Transaction = {
  id: string; partnerId: string; partner: string; partnerCode?: string; type: string; format: string; status: string;
  businessId: string | null; createdAt: string; attempts: number; canonical?: string; outbound?: string;
  outboundFormat?: string; deliveryDeadLetterFrom?: string; deliveryErrorCode?: string; deliveryAttempts?: number; isTest?: boolean;
};
export type Paged = { items: Transaction[]; total: number; page: number; size: number };
export type Audit = { id: number; subjectId: string; actor: string; action: string; createdAt: string; category?: string; partner?: string; transactionId?: string };
export type Rule = { source: string | null; target: string; operation: string; argument?: string; default?: string; required?: boolean };
export type Version = { id: string; partnerId: string; type: string; format: string; state: string; active: boolean; rules: string; createdAt: string };
export type Session = { username: string; role: string };
export type Diagnosis = {
  provider: string; probableCause: string; evidence: string[]; correctiveAction: string;
  retryRecommended: boolean; confidence: number | null; reviewRequired?: boolean; fallbackReason?: string;
};
export const docTypes = ['PurchaseOrder', 'Shipment', 'Invoice', 'Acknowledgment'];
export const formats = ['Json', 'Xml', 'Csv', 'X12'];
export const states = ['Received', 'Queued', 'Processing', 'AwaitingMappingApproval', 'ValidationFailed', 'Processed', 'DeliveryPending', 'Delivered', 'Failed', 'DeadLettered'];
export const words = (value: string) => value.replace(/([a-z])([A-Z])/g, '$1 $2');
export const date = (value: string) => new Intl.DateTimeFormat(undefined, { dateStyle: 'medium', timeStyle: 'short', timeZone: 'UTC' }).format(new Date(value)) + ' UTC' ;
export const failure = (state: string) => ['ValidationFailed', 'Failed', 'DeadLettered'].includes(state);
export const success = (state: string) => ['Processed', 'Delivered'].includes(state);

export class ApiError extends Error {
  constructor(public readonly status: number, message: string) {
    super(message);
    this.name = 'ApiError';
  }
}

export const browserDemo = import.meta.env.MODE === "browser-demo";

export async function api<T>(path: string, body?: unknown, method = body === undefined ? 'GET' : 'POST', cancel?: AbortSignal): Promise<T> {
  if (browserDemo) {
    try { return await (await import('./demo/service')).demoRequest<T>(path, body, method); }
    catch (error) {
      if (error instanceof Error && 'status' in error) throw new ApiError(Number(error.status), error.message);
      throw error;
    }
  }
  const form = body instanceof FormData;
  const deadline = AbortSignal.timeout(45_000);
  const signal = cancel ? AbortSignal.any([cancel, deadline]) : deadline;
  try {
    const response = await fetch('/api' + path, {
      method, credentials: 'same-origin', signal,
      headers: body === undefined || form ? undefined : { 'Content-Type': 'application/json' },
      body: body === undefined ? undefined : form ? body : JSON.stringify(body),
    });
    if (!response.ok) {
      if (response.status === 401 && path !== '/auth/login') window.dispatchEvent(new Event('syncforge:session-expired'));
      const data = await response.json().catch(() => null);
      const issues = data?.issues?.map((issue: { field: string; message: string }) =>
        [issue.field, issue.message].filter(Boolean).join(' — ')).join(' ');
      throw new ApiError(response.status, issues || data?.message || data?.title ||
        (response.status === 401 ? 'Sign in to continue.' : response.status === 429 ? 'Too many requests. Wait a moment and try again.' : `Request failed (${response.status}).`));
    }
    if (response.status === 204) return undefined as T;
    return await (response.headers.get('content-type')?.includes('json') ? response.json() : response.text()) as T;
  } catch (error) {
    if (deadline.aborted && !cancel?.aborted) throw new ApiError(408, 'The request timed out. Check its status before retrying.');
    throw error;
  }
}

export function useApi<T>(path: string, poll: boolean | number = false, enabled = true) {
  return useQuery({ queryKey: [path], queryFn: ({ signal }) => api<T>(path, undefined, 'GET', signal), enabled,
    refetchInterval: ({ state }) => {
      if (!poll) return false;
      if (state.error instanceof ApiError) {
        if ([401, 403].includes(state.error.status)) return false;
        if (state.error.status === 429) return 60_000;
      }
      return typeof poll === 'number' ? poll : 5000;
    } });
}
