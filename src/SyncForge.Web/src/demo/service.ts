import type { Audit, Diagnosis, Partner, Rule, Transaction, Version } from '../api';
import { DocumentIssue, checkSize, formatOf, maxBytes, suggest, transform } from './documents';
import { samples } from './samples';

const key = 'syncforge.browser-demo.v1';
const browserSession = { username: 'Visitor', role: 'Browser workspace owner' };
type Issue = { code: string; field: string; message: string };
type Item = {
  transaction: Transaction; original: string; issues: Issue[]; duration: number;
  attempts: { id: string; number: number; outcome: string; startedAt: string; finishedAt: string }[];
  diagnoses: { id: string; result: string; createdAt: string }[];
};
type Workspace = { partners: Partner[]; versions: Version[]; items: Item[]; audit: Audit[]; auditSequence: number };
class DemoError extends Error {
  constructor(public readonly status: number, message: string) { super(message); }
}
function fail(status: number, message: string): never { throw new DemoError(status, message); }
const now = () => new Date().toISOString();
const id = () => crypto.randomUUID();
const isFailure = (item: Item) => ['ValidationFailed', 'Failed', 'DeadLettered'].includes(item.transaction.status);
const requiresAttention = (item: Item) => isFailure(item) || item.transaction.status === 'AwaitingMappingApproval';
const isSuccess = (item: Item) => item.transaction.status === 'Processed';

function audit(db: Workspace, subjectId: string, action: string, category: string, time = now()) {
  db.audit.unshift({ id: ++db.auditSequence, subjectId, action, actor: 'Browser demo', createdAt: time, category,
    ...(category === 'Transaction' ? { transactionId: subjectId } : {}) });
  if (db.audit.length > 250) db.audit.pop();
}
function partner(id: string, name: string, type: string, inputFormat: string, documentTypes: string[]): Partner {
  return { id, code: 'DEMO-' + id.toUpperCase(), name, type, inputFormat, documentTypes, contact: '', active: true,
    outputFormat: 'Json', protocol: 'Rest', endpointKey: null, requiredFields: [] };
}
function approvedRules(type: string, content: string) {
  return suggest(content, type).suggestion.suggestions.map(({ source, target, operation }) => ({ source, target, operation }));
}
function seed(): Workspace {
  const db: Workspace = { partners: [
    partner('supplier', 'Cobalt Office Supply', 'Supplier', 'Json', ['PurchaseOrder']),
    partner('carrier', 'Juniper Freight', 'Carrier', 'Xml', ['Shipment']),
    partner('warehouse', 'Orchard Fulfillment', 'Warehouse', 'Csv', ['Shipment']),
    partner('retail', 'Harbor & Pine Retail', 'Retailer', 'X12', ['PurchaseOrder', 'Shipment', 'Invoice', 'Acknowledgment']),
  ], items: [], versions: [], audit: [], auditSequence: 0 };
  const time = Date.now();
  for (const [index, sample] of samples.entries()) {
    if (sample.id === 'unfamiliar') continue;
    const stamp = new Date(time - (samples.length - index) * 3_600_000).toISOString();
    const format = formatOf(sample.content);
    if (['json', 'xml', 'csv'].includes(sample.id)) db.versions.push({
      id: 'seed-' + sample.id, partnerId: sample.partnerId, type: sample.type, format,
      state: 'Approved', active: true, rules: JSON.stringify(approvedRules(sample.type, sample.content)), createdAt: stamp,
    });
    const item = makeItem(db, sample.partnerId, sample.type, sample.content, true, 'sample-' + sample.id, stamp);
    item.transaction.isTest = false;
  }
  return db;
}
let workspace: Workspace | undefined;
function read(): Workspace {
  try {
    const stored = localStorage.getItem(key);
    if (stored) return JSON.parse(stored) as Workspace;
    const initial = seed();
    localStorage.setItem(key, JSON.stringify(initial));
    return initial;
  } catch { /* Restricted browser storage falls back to this tab. */ }
  return workspace ??= seed();
}
function write(db: Workspace) {
  const data = JSON.stringify(db);
  if (data.length > 1_500_000) fail(413, 'Browser storage limit reached. Reset demo data before continuing.');
  try { localStorage.setItem(key, data); }
  catch (error) {
    if (error instanceof DOMException && error.name === 'QuotaExceededError') fail(413, 'Browser storage is full. Reset demo data before continuing.');
  }
  workspace = db;
}
export function resetWorkspace() {
  workspace = undefined;
  try { localStorage.removeItem(key); } catch { /* In-memory workspace is cleared. */ }
}
function lookupPartner(db: Workspace, id: string) {
  return db.partners.find(p => p.id === id) ?? fail(404, 'Trading partner unavailable.');
}
function process(db: Workspace, item: Item, stamp = now()) {
  const t = item.transaction;
  const start = performance.now();
  t.attempts++;
  item.issues = [];
  try {
    checkSize(item.original);
    const version = db.versions.find(v => v.active && v.partnerId === t.partnerId && v.type === t.type && v.format === t.format);
    if (!version && t.format !== 'X12') {
      // Parse and validate the input before classifying missing approval.
      suggest(item.original, t.type);
      t.status = 'AwaitingMappingApproval';
      item.issues.push({ code: 'mapping.awaiting_approval', field: '', message: 'Approve a matching mapping and replay this document.' });
    } else {
      const result = transform(item.original, t.type, version ? JSON.parse(version.rules) as Rule[] : []);
      t.canonical = JSON.stringify(result, null, 2);
      t.outbound = t.canonical;
      t.outboundFormat = 'Json';
      t.businessId = String(result.invoiceId ?? result.shipmentId ?? result.orderId ?? result.transactionControl ?? t.id);
      t.status = 'Processed';
    }
  } catch (error) {
    if (!(error instanceof DocumentIssue)) throw error;
    t.status = 'ValidationFailed';
    item.issues.push({ code: error.code, field: error.field, message: error.message });
  }
  item.duration += performance.now() - start;
  item.attempts.push({ id: id(), number: t.attempts, outcome: t.status, startedAt: stamp, finishedAt: stamp });
  audit(db, t.id, 'Browser processing · ' + t.status, 'Transaction', stamp);
}
function makeItem(db: Workspace, partnerId: string, type: string, original: string, test = false, txId: string = id(), stamp = now()) {
  checkSize(original);
  const p = lookupPartner(db, partnerId);
  if ((!test && !p.active) || !p.documentTypes.includes(type)) fail(422, 'Choose an enabled partner and document type.');
  const format = formatOf(original);
  if (p.inputFormat && p.inputFormat !== format) fail(422, 'The input format differs from the partner configuration.');
  if (db.items.length >= 60) fail(413, 'This workspace can hold up to 60 documents. Reset demo data before continuing.');
  const item: Item = { transaction: { id: txId, partnerId, partner: p.name, partnerCode: p.code, type, format,
    status: 'Received', businessId: null, createdAt: stamp, attempts: 0, isTest: test }, original, issues: [], attempts: [], diagnoses: [], duration: 0 };
  audit(db, txId, 'Document accepted locally', 'Transaction', stamp);
  process(db, item, stamp);
  db.items.unshift(item);
  return item;
}

function filtered(db: Workspace, query: URLSearchParams) {
  const search = query.get('search')?.toLowerCase();
  const before = query.get('to'), after = query.get('from');
  const days = Number(query.get('days') ?? 0);
  const earliest = days > 0 ? new Date(Date.now() - days * 86_400_000).toISOString() : undefined;
  return db.items.filter(item => {
    const t = item.transaction;
    return (!query.get('failedOnly') || requiresAttention(item)) &&
      (!query.get('partnerId') || query.get('partnerId') === t.partnerId) &&
      (!query.get('type') || query.get('type') === t.type) && (!query.get('status') || query.get('status') === t.status) &&
      (!search || [t.id, t.businessId, t.partner].some(value => value?.toLowerCase().includes(search))) &&
      (!before || t.createdAt < before) && (!after || t.createdAt >= after) && (!earliest || t.createdAt >= earliest);
  });
}
function count<T>(items: Item[], key: (item: Item) => T) {
  const totals = new Map<T, number>();
  for (const item of items) { const k = key(item); totals.set(k, (totals.get(k) ?? 0) + 1); }
  return [...totals];
}
function dashboard(db: Workspace, route: string, query: URLSearchParams) {
  const items = filtered(db, query);
  const successful = items.filter(isSuccess).length;
  const failed = items.filter(isFailure).length;
  const activePartners = db.partners.filter(p => p.active && (!query.get('partnerId') || p.id === query.get('partnerId'))).length;
  if (route.endsWith('/summary')) return {
    total: items.length, successful, failed, pending: items.length - successful - failed, activePartners,
    successRate: items.length ? successful * 100 / items.length : 0,
    averageLatency: items.length ? items.reduce((sum, item) => sum + item.duration, 0) / items.length : 0,
    retries: items.reduce((sum, item) => sum + Math.max(0, item.transaction.attempts - 1), 0),
    awaitingApproval: items.filter(item => item.transaction.status === 'AwaitingMappingApproval').length,
    deliveryFailures: 0, demoPartners: activePartners,
  };
  const partners = count(items, item => item.transaction.partnerId).map(([id, count]) => {
    const p = lookupPartner(db, id);
    return { id, count, name: p.name, code: p.code };
  });
  if (route.endsWith('/partner-counts')) return { partners };
  return {
    partners,
    documents: count(items, item => item.transaction.type).map(([type, count]) => ({ type, count })),
    trends: count(items, item => item.transaction.createdAt.slice(0, 10) + ':' + item.transaction.status)
      .map(([key, count]) => { const [date, status] = key.split(':'); return { date, status, count }; }),
  };
}
function detail(db: Workspace, item: Item) {
  const t = item.transaction;
  return { transaction: t, partner: lookupPartner(db, t.partnerId), correlationId: t.id,
    issues: item.issues, attempts: item.attempts, diagnoses: item.diagnoses, timeline: db.audit.filter(a => a.subjectId === t.id) };
}
function diagnosis(item: Item): Diagnosis {
  const issue = item.issues[0];
  if (!issue) fail(409, 'This transaction has no active processing issue.');
  const approval = issue.code === 'mapping.awaiting_approval';
  return { provider: 'Rule-based', probableCause: issue.message, evidence: [issue.code],
    correctiveAction: approval ? 'Review and approve the mapping in Mapping Studio, then replay.' :
      'Correct the source document or mapping, then submit a corrected document.',
    retryRecommended: approval, reviewRequired: true, confidence: null };
}
async function request(path: string, body: unknown, method: string): Promise<unknown> {
  const [route, search] = path.split('?');
  const query = new URLSearchParams(search);
  if (route === '/auth/session') return browserSession;
  if (route === '/health') return { status: 'Healthy', database: 'Browser-local storage' };
  if (route === '/health/storage') return { blob: 'Local payloads', queue: 'In-browser processing' };
  if (route === '/assistant/status') return { configuredProvider: 'Rule-based', fallbackProvider: 'Rule-based', state: 'browserLocal' };

  if (route === '/transactions/upload') {
    if (!(body instanceof FormData)) fail(400, 'Choose a document file.');
    const file = body.get('file');
    if (!(file instanceof File)) fail(400, 'Choose a document file.');
    if (file.size > maxBytes) fail(413, 'Browser demo documents are limited to 128 KiB.');
    const content = await file.text();
    return request('/transactions/ingest', { partnerId: body.get('partnerId'), type: body.get('type'), content }, 'POST');
  }
  const db = method === 'GET' ? read() : structuredClone(read());
  if (route.startsWith('/dashboard/')) return dashboard(db, route, query);
  const [, group, itemId, action] = route.split('/');
  if (method === 'GET') {
    if (group === 'partners') {
      if (!itemId) return db.partners;
      const p = lookupPartner(db, itemId);
      if (action === 'guide') return [p.name, p.code, 'Browser demonstration · synthetic data only', ...p.documentTypes]
        .join('\n');
      return p;
    }
    if (group === 'mappings') return itemId ? db.audit.filter(a => a.subjectId === itemId) :
      db.versions.filter(v => !query.get('partnerId') || query.get('partnerId') === v.partnerId);
    if (group === 'audit-events') {
      const search = query.get('search')?.toLowerCase() ?? '';
      return db.audit.filter(a => (!query.get('category') || a.category === query.get('category')) &&
        [a.action, a.actor, a.subjectId].some(value => value.toLowerCase().includes(search)))
        .slice((Number(query.get('page') ?? 1) - 1) * 50, Number(query.get('page') ?? 1) * 50);
    }
    if (group === 'transactions') {
      if (!itemId) {
        const page = Math.max(1, Number(query.get('page') ?? 1));
        const size = Math.max(1, Math.min(50, Number(query.get('size') ?? 20)));
        const items = filtered(db, query);
        if (query.get('oldest') === 'true') items.reverse();
        return { items: items.slice((page - 1) * size, page * size).map(item => item.transaction), total: items.length, page, size };
      }
      const item = db.items.find(item => item.transaction.id === itemId) ?? fail(404, 'Transaction unavailable.');
      if (action === 'payload') {
        const kind = query.get('kind');
        return (kind === 'canonical' ? item.transaction.canonical : kind === 'outbound' ? item.transaction.outbound : item.original) ??
          fail(404, 'This payload is not available.');
      }
      return detail(db, item);
    }
  }
  if (group === 'partners') {
    const input = body as Partner;
    const existing = itemId ? lookupPartner(db, itemId) : undefined;
    const name = input.name?.trim(), code = input.code?.trim().toUpperCase();
    if (!name || name.length > 100 || !code || !/^[A-Z0-9-]{2,40}$/.test(code) || !input.documentTypes?.length)
      fail(422, 'Enter a name, valid code and at least one document type.');
    if (input.protocol !== 'Rest' || input.endpointKey || input.outputFormat !== 'Json')
      fail(422, 'The browser workspace supports local uploads and JSON output.');
    if (db.partners.some(p => p.code === code && p.id !== itemId)) fail(409, 'This partner code already exists.');
    if (!existing && db.partners.length >= 20) fail(413, 'This workspace can hold up to 20 partners.');
    const p = { ...input, id: itemId ?? id(), name, code, contact: '', endpointKey: null };
    db.partners = existing ? db.partners.map(current => current.id === p.id ? p : current) : [...db.partners, p];
    audit(db, p.id, existing ? 'Trading partner updated' : 'Trading partner created', 'Partner');
    write(db);
    return p;
  }
  if (group === 'mappings') {
    const input = body as { partnerId: string; type: string; content: string; format: string; rules: Rule[] };
    if (itemId === 'suggest') return suggest(input.content, input.type);
    if (itemId === 'preview') return transform(input.content, input.type, input.rules);
    if (!itemId) {
      const partner = lookupPartner(db, input.partnerId);
      if (!partner.documentTypes.includes(input.type) || (partner.inputFormat && partner.inputFormat !== input.format) ||
          input.format !== formatOf(input.content) || input.format === 'X12') fail(422, 'This mapping does not match the partner configuration.');
      if (db.versions.length >= 60) fail(413, 'This workspace can hold up to 60 mappings.');
      transform(input.content, input.type, input.rules);
      const v: Version = { id: id(), partnerId: input.partnerId, type: input.type, format: input.format, state: 'Draft',
        active: false, rules: JSON.stringify(input.rules), createdAt: now() };
      db.versions.unshift(v);
      audit(db, v.id, 'Mapping draft preview validated and saved', 'Mapping');
      write(db);
      return v;
    }
    const v = db.versions.find(v => v.id === itemId) ?? fail(404, 'Mapping unavailable.');
    if (action === 'reject' && v.state === 'Draft') v.state = 'Rejected';
    else if ((action === 'approve' && v.state === 'Draft') || (action === 'rollback' && v.state === 'Approved' && !v.active)) {
      for (const current of db.versions) if (current.partnerId === v.partnerId && current.type === v.type && current.format === v.format) current.active = false;
      v.state = 'Approved';
      v.active = true;
    } else fail(409, 'This mapping action is unavailable.');
    audit(db, v.id, 'Mapping ' + action, 'Mapping');
    write(db);
    return v;
  }
  if (group === 'transactions') {
    if (itemId === 'ingest') {
      const input = body as { partnerId: string; type: string; content: string; test?: boolean };
      const item = makeItem(db, input.partnerId, input.type, input.content, input.test);
      write(db);
      return { id: item.transaction.id, status: item.transaction.status };
    }
    const item = db.items.find(item => item.transaction.id === itemId) ?? fail(404, 'Transaction unavailable.');
    if (!requiresAttention(item)) fail(409, 'This transaction does not require recovery.');
    if (action === 'retry') {
      if (item.attempts.length >= 10) fail(409, 'This document reached its browser replay limit.');
      audit(db, itemId, 'Visitor requested local replay', 'Transaction');
      process(db, item);
    } else if (action === 'diagnose') {
      if (item.diagnoses.length >= 10) fail(409, 'This document reached its diagnosis limit.');
      item.diagnoses.unshift({ id: id(), createdAt: now(), result: JSON.stringify(diagnosis(item)) });
      audit(db, itemId, 'Rule-based diagnosis saved', 'Transaction');
    } else fail(404, 'This browser operation is unavailable.');
    write(db);
    return detail(db, item);
  }
  fail(404, 'This browser operation is unavailable.');
}

export async function demoRequest<T>(path: string, body: unknown, method: string): Promise<T> {
  return await request(path, body, method) as T;
}
