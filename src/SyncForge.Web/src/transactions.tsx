import { useState } from 'react';
import { Link, useNavigate, useParams } from 'react-router-dom';
import { useQueryClient } from '@tanstack/react-query';
import { ArrowLeft, Download, RotateCcw, Sparkles, Upload } from 'lucide-react';
import { api, browserDemo, type Audit, date, type Diagnosis, docTypes, type Paged, type Partner, states, type Transaction, useApi, words } from './api';
import { Badge, Empty, ErrorText, Heading, Loading, Panel, Select } from './ui';
import { DownloadLink } from './demo/download';
import { samples } from './demo/samples';
import { CopyText, PayloadViewer } from './payload';

export function TransactionTable({ items, loading }: { items: Transaction[]; loading?: boolean }) {
  if (loading) return <Loading label="Loading transactions…" />;
  if (!items.length) return <Empty>No matching transactions.</Empty>;
  return <div className="table-wrap" role="region" aria-label="Transactions table" tabIndex={0}><table><thead><tr><th>Transaction</th><th>Trading partner</th><th>Document</th><th>Status</th><th>Received</th></tr></thead>
    <tbody>{items.map(item => <tr key={item.id}>
      <td><Link to={`/transactions/${item.id}`} className="table-link">{item.businessId || item.id.slice(0, 12)}</Link>{item.isTest && <small className="quiet">Onboarding test</small>}</td>
      <td>{item.partner}{item.partnerCode?.startsWith('DEMO-') && <small className="quiet">Demo partner</small>}</td><td>{words(item.type)} <small className="quiet">{item.format.toUpperCase()}</small></td>
      <td><Badge state={item.status} /></td><td>{date(item.createdAt)}</td>
    </tr>)}</tbody></table></div>;
}

export function Transactions({ mode }: { mode: 'transactions' | 'documents' | 'failed' | 'diagnostics' }) {
  const failed = mode === 'failed' || mode === 'diagnostics';
  const [filters, setFilters] = useState<Record<string, string>>({ status: '' });
  const [page, setPage] = useState(1);
  const [upload, setUpload] = useState(false);
  const partners = useApi<Partner[]>('/partners');
  const params = new URLSearchParams({ page: String(page) });
  if (failed) params.set('failedOnly', 'true');
  Object.entries(filters).forEach(([key, value]) => {
    if (value) params.set(key, key === 'from' || key === 'to' ? new Date(value).toISOString() : value);
  });
  const rows = useApi<Paged>(`/transactions?${params}`, true);
  function filter(key: string, value: string) { setPage(1); setFilters(current => ({ ...current, [key]: value })); }
  const title = { transactions: 'Transactions', documents: 'Document Explorer', failed: 'Failed Transactions', diagnostics: browserDemo ? 'Diagnostics' : 'AI Diagnostics' }[mode];
  return <><Heading title={title} subtitle={mode === 'diagnostics' ? 'Open a failed transaction to request or review a diagnosis.' : 'Filter document activity and inspect individual processing records.'}
    action={!failed && <button className="primary" onClick={() => setUpload(!upload)}><Upload size={17} /> Upload document</button>} />
    {upload && <Uploader partners={partners.data ?? []} />}
    <Panel title="Transaction records" action={<span className="quiet">{rows.data?.total ?? '—'} records</span>}>
      <div className="filters">
        <label>Search<input placeholder="Business ID or correlation ID" value={filters.search ?? ''} onChange={e => filter('search', e.target.value)} /></label>
        <Select label="Status" value={filters.status} empty={failed ? 'All failures and review' : 'All statuses'} options={failed ? ['ValidationFailed', 'Failed', 'DeadLettered', 'AwaitingMappingApproval'] : states} onChange={v => filter('status', v)} />
        <Select label="Partner" value={filters.partnerId ?? ''} empty="All partners" options={(partners.data ?? []).map(p => [p.id, p.name])} onChange={v => filter('partnerId', v)} />
        <Select label="Document type" value={filters.type ?? ''} empty="All types" options={docTypes} onChange={v => filter('type', v)} />
        <label>From UTC<input type="date" value={filters.from ?? ''} onChange={e => filter('from', e.target.value)} /></label>
        <label>Before UTC<input type="date" value={filters.to ?? ''} onChange={e => filter('to', e.target.value)} /></label>
        <Select label="Sort" value={filters.oldest ?? 'false'} options={[[ 'false', 'Newest first' ], [ 'true', 'Oldest first' ]]} onChange={v => filter('oldest', v)} />
      </div>
      <ErrorText error={rows.error} /><TransactionTable items={rows.data?.items ?? []} loading={rows.isPending} />
      <div className="pager"><button disabled={page === 1} onClick={() => setPage(page - 1)}>Previous</button><span>Page {page}</span><button disabled={!rows.data || page * rows.data.size >= rows.data.total} onClick={() => setPage(page + 1)}>Next</button></div>
    </Panel>
  </>;
}
function Uploader({ partners }: { partners: Partner[] }) {
  const [fixture, setFixture] = useState('');
  const [partnerId, setPartnerId] = useState('');
  const [type, setType] = useState('');
  const [error, setError] = useState<unknown>();
  const [pending, setPending] = useState(false);
  const navigate = useNavigate();
  return <Panel title="Upload inbound document"><form className="form-grid" onSubmit={async event => {
    event.preventDefault(); setPending(true); setError(null);
    const body = new FormData(event.currentTarget); body.set('partnerId', partnerId); body.set('type', type);
    try {
      const sample = browserDemo ? samples.find(item => item.id === body.get('sample')) : undefined;
      const result = await (sample
        ? api<{ id: string }>('/transactions/ingest', { partnerId: sample.partnerId, type: sample.type, content: sample.content })
        : api<{ id: string }>('/transactions/upload', body));
      navigate(`/transactions/${result.id}`);
    }
    catch (failure) { setError(failure); } finally { setPending(false); }
  }}>
    {browserDemo && <label className="wide">Synthetic sample<select name="sample" value={fixture} onChange={event => setFixture(event.target.value)}>
      <option value="">Use a local file</option>{samples.map(sample => <option key={sample.id} value={sample.id}>{sample.name}</option>)}
    </select></label>}
    {!fixture && <><Select label="Trading partner" value={partnerId} empty="Choose partner" options={partners.filter(p => p.active).map(p => [p.id, p.name])} onChange={v => { setPartnerId(v); setType(''); }} />
    <Select label="Document type" value={type} empty="Choose type" options={partners.find(p => p.id === partnerId)?.documentTypes ?? []} onChange={setType} />
    <label>File<input type="file" name="file" required /></label></>}<div><button className="primary" disabled={pending || (!fixture && (!partnerId || !type))}>Submit document</button></div><ErrorText error={error} />
  </form></Panel>;
}

type Detail = { transaction: Transaction; partner?: { name: string; code: string }; correlationId: string; order?: string; advisories?: string[]; timeline: Audit[];
  issues: { code: string; field: string; message: string }[];
  attempts: { id: string; number: number; outcome: string; startedAt: string; finishedAt?: string }[];
  diagnoses: { id: string; result: string; createdAt: string }[] };
export function TransactionDetail() {
  const { id } = useParams();
  const key = `/transactions/${id}`;
  const detail = useApi<Detail>(key, true);
  const client = useQueryClient();
  const [notice, setNotice] = useState('');
  const provider = useApi<{ configuredProvider: string }>('/assistant/status', false, Boolean(detail.data));
  const [payloadKind, setPayloadKind] = useState('original');
  const payload = useApi<string>(`${key}/payload?kind=${payloadKind}`, false, Boolean(detail.data));
  const [error, setError] = useState<unknown>();
  const [pending, setPending] = useState(false);
  const t = detail.data?.transaction;
  async function action(name: string) {
    setPending(true); setError(null); setNotice('');
    try { await api(`${key}/${name}`, {}); await client.invalidateQueries({ queryKey: [key] }); setNotice(name === 'retry' ? (browserDemo ? 'Local replay finished.' : 'Replay scheduled.') : 'Diagnosis saved.'); }
    catch (failure) { setError(failure); } finally { setPending(false); }
  }
  let rendered = payload.data;
  if (rendered && t) {
    const format = payloadKind === 'canonical' ? 'Json' : payloadKind === 'outbound' ? t.outboundFormat : t.format;
    if (format === 'Json') { try { rendered = JSON.stringify(JSON.parse(rendered), null, 2); } catch { /* display original */ } }
    if (format === 'Xml') rendered = formatXml(rendered);
  }
  const format = payloadKind === 'canonical' ? 'Json' : payloadKind === 'outbound' ? t?.outboundFormat : t?.format;
  const eligible = t && ['AwaitingMappingApproval', 'ValidationFailed', 'Failed', 'DeadLettered'].includes(t.status);
  return <><Link className="back" to="/transactions"><ArrowLeft size={16} /> Transactions</Link>
    <Heading title={t?.businessId || 'Transaction detail'} subtitle={detail.data?.correlationId} action={t && <Badge state={t.status} />} />
    <ErrorText error={detail.error || error} />{notice && <p className="notice" role="status">{notice}</p>}{detail.isPending && <Loading label="Loading transaction…" />}
    {t && detail.data && <>
      <Panel title="Processing summary"><dl><dt>Correlation ID</dt><dd className="mono">{detail.data.correlationId}</dd><dt>Partner</dt><dd>{detail.data.partner?.name ?? '—'}{detail.data.partner?.code.startsWith('DEMO-') ? ' · Demo partner' : ''}</dd><dt>Document</dt><dd>{words(t.type)} · {t.format.toUpperCase()}</dd><dt>Received</dt><dd>{date(t.createdAt)}</dd>{Boolean(t.deliveryAttempts) && <><dt>Delivery attempts</dt><dd>{t.deliveryAttempts}</dd></>}{t.deliveryErrorCode && <><dt>Delivery issue</dt><dd>{t.deliveryErrorCode}</dd></>}
        {detail.data.order && <><dt>Related order</dt><dd><Link to={`/transactions/${detail.data.order}`}>Open purchase order</Link></dd></>}</dl>
        {t.status === 'ValidationFailed' && <p className="inside quiet">Validation failure. Review the issues and correct the input or mapping before resubmitting.</p>}
        {t.deliveryDeadLetterFrom && <p className="inside quiet">Delivery dead letter. Check the partner connection and replay the stored output after it is available.</p>}
        {t.status === 'AwaitingMappingApproval' && <p className="inside quiet">Approve a matching mapping version before replaying this transaction.</p>}
        {!!detail.data.advisories?.length && <ul className="inside quiet" aria-label="Document advisories">
          {detail.data.advisories.map(code => <li key={code}>{code === 'transaction.duplicate'
            ? 'A duplicate receipt was ignored.' : 'The referenced order has no matching record for this partner.'}</li>)}</ul>}
        {(eligible || Boolean(detail.data.advisories?.length)) && <div className="actions inside">{eligible && <button disabled={pending || (Boolean(t.outbound) && t.outboundFormat === 'X12' && !t.deliveryDeadLetterFrom)} onClick={() => { if (window.confirm('Replay this transaction? A delivery retry will resend the existing output.')) void action('retry'); }}><RotateCcw size={16} /> Replay</button>}<button disabled={pending} onClick={() => void action('diagnose')}><Sparkles size={16} /> Request diagnosis</button></div>}
      </Panel>
      <Panel title="Document payload" action={<div className="actions">{payload.data !== undefined && <><CopyText key={payloadKind} value={payload.data} label="Copy payload" /><DownloadLink className="button" path={`${key}/payload?kind=${payloadKind}&download=true`} filename={`syncforge-${payloadKind}.${format?.toLowerCase() ?? 'txt'}`}><Download size={16} /> Download</DownloadLink></>}</div>}>
        <div className="tabs">{['original', 'canonical', 'outbound'].map(kind => <button key={kind} aria-pressed={kind === payloadKind} className={kind === payloadKind ? 'selected' : ''} disabled={kind === 'canonical' && !t.canonical || kind === 'outbound' && !t.outbound} onClick={() => setPayloadKind(kind)}>{kind}</button>)}</div>
        <ErrorText error={payload.error} />{payload.isPending ? <Loading label="Loading payload…" /> : rendered !== undefined && payload.data !== undefined && <PayloadViewer key={payloadKind} source={payload.data} formatted={rendered} format={format} />}
      </Panel>
      <div className="equal-grid">
        <Panel title="Validation issues">{detail.data.issues.length ? <ul className="activity-list">{detail.data.issues.map((issue, index) => <li key={index}><strong>{issue.field || issue.code}</strong><span>{issue.message}</span></li>)}</ul> : <Empty>No validation issues recorded.</Empty>}</Panel>
        <Panel title="Processing attempts">{detail.data.attempts.length ? <ul className="activity-list">{detail.data.attempts.map(attempt => <li key={attempt.id}><strong>Attempt {attempt.number} · {attempt.outcome}</strong><span>{date(attempt.startedAt)}</span></li>)}</ul> : <Empty>No processing attempts yet.</Empty>}</Panel>
      </div>
      <Panel title="Processing timeline"><ul className="activity-list">{detail.data.timeline.map(item => <li key={item.id}><strong>{item.action}</strong><span>{item.actor} · {date(item.createdAt)}</span></li>)}</ul></Panel>
      <Panel title="Diagnostic history" action={<span className="quiet">{browserDemo ? 'Rule-based · runs in browser' : provider.data?.configuredProvider === 'Rule-based' ? 'OpenAI not configured' : provider.data?.configuredProvider === 'OpenAI' ? 'OpenAI configured' : ''}</span>}>{detail.data.diagnoses.length ? detail.data.diagnoses.map(record => {
        const diagnosis = JSON.parse(record.result) as Diagnosis;
        return <article className="diagnosis" key={record.id}><small>{diagnosis.provider} · {date(record.createdAt)} · {diagnosis.reviewRequired === false ? 'Review optional' : 'Review required'}{diagnosis.confidence != null && ` · ${Math.round(diagnosis.confidence * 100)}% confidence`}</small>{diagnosis.fallbackReason && <p className="quiet">{diagnosis.fallbackReason}</p>}<h3>{diagnosis.probableCause}</h3><p>{diagnosis.correctiveAction}</p><p>{diagnosis.retryRecommended ? 'Replay may help after investigation.' : 'Inspect and correct the input before resubmitting.'}</p>{diagnosis.evidence.length > 0 && <p className="mono">{diagnosis.evidence.join(', ')}</p>}</article>;
      }) : <Empty>No diagnoses recorded.</Empty>}</Panel>
    </>}
  </>;
}

function formatXml(source: string) {
  if (browserDemo && /<!\s*(?:DOCTYPE|ENTITY)/i.test(source)) return source;
  const doc = new DOMParser().parseFromString(source, 'application/xml');
  if (doc.querySelector('parsererror')) return source;
  return source.replace(/>\s*</g, '>\n<').split('\n').reduce<{ indent: number; lines: string[] }>((output, line) => {
    if (line.startsWith('</')) output.indent = Math.max(0, output.indent - 1);
    output.lines.push('  '.repeat(output.indent) + line);
    if (/^<[^/!?][^>]*>$/.test(line) && !line.endsWith('/>')) output.indent++;
    return output;
  }, { indent: 0, lines: [] }).lines.join('\n');
}
