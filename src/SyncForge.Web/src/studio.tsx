import { useState } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import { GitCompare, Plus, Sparkles, Trash2 } from 'lucide-react';
import { useSearchParams } from 'react-router-dom';
import { maxBytes } from './demo/documents';
import { samples } from './demo/samples';
import { api, browserDemo, type Audit, date, docTypes, formats, type Partner, type Rule, useApi, type Version } from './api';
import { Badge, Empty, ErrorText, Heading, Panel, Select } from './ui';

type Suggestions = { format: string; fields: string[]; targets: string[]; required?: string[]; profiles?: { path: string; type: string }[]; suggestion: {
  provider: string; fallbackReason?: string; suggestions: { source: string; target: string; operation: string; confidence: number | null; explanation: string; sourceType?: string; targetType?: string; argument?: string }[];
  missing: string[]; ambiguous: string[]; warnings: string[];
} };
const operations = ['copy', 'trim', 'upper', 'decimal', 'date', 'enum', 'multiply'];

export function Studio({ admin }: { admin: boolean }) {
  const [params] = useSearchParams();
  const [partnerId, setPartnerId] = useState(params.get('partner') ?? '');
  const [type, setType] = useState(params.get('type') ?? 'PurchaseOrder');
  const [format, setFormat] = useState('Json');
  const [content, setContent] = useState(() => params.has('partner') ? sessionStorage.getItem(browserDemo ? 'syncforge.browser.sample' : 'syncforge.sample') ?? '' : '');
  const assistant = useApi<{ configuredProvider: string; state?: string }>('/assistant/status');
  const [assisted, setAssisted] = useState(false);
  const [origin, setOrigin] = useState('Manual draft');
  const [notice, setNotice] = useState('');
  const [rules, setRules] = useState<Rule[]>([]);
  const [schema, setSchema] = useState<Suggestions>();
  const [preview, setPreview] = useState<string>();
  const [selected, setSelected] = useState('');
  const [comparison, setComparison] = useState('');
  const [error, setError] = useState<unknown>();
  const [pending, setPending] = useState(false);
  const client = useQueryClient();
  const partners = useApi<Partner[]>('/partners');
  const versionPath = `/mappings${partnerId ? `?partnerId=${partnerId}` : ''}`;
  const versions = useApi<Version[]>(versionPath);
  const history = useApi<Audit[]>(`/mappings/${selected}/history`, false, Boolean(selected));
  const left = versions.data?.find(version => version.id === selected);
  const right = versions.data?.find(version => version.id === comparison);
  async function run(operation: () => Promise<void>) {
    setError(null); setPending(true); setNotice('');
    try { await operation(); } catch (failure) { setError(failure); } finally { setPending(false); }
  }
  function change(index: number, value: Partial<Rule>) { setOrigin('Manually edited draft'); setRules(current => current.map((rule, i) => i === index ? { ...rule, ...value } : rule)); setPreview(undefined); }
  function reset() { setSchema(undefined); setPreview(undefined); }
  async function decision(id: string, status: string) {
    await api(`/mappings/${id}/${status}`, {});
    await client.invalidateQueries({ queryKey: [versionPath] });
    await client.invalidateQueries({ queryKey: [`/mappings/${id}/history`] });
    setNotice(status === 'rollback' ? 'Mapping restored.' : status === 'approve' ? 'Mapping approved.' : 'Draft rejected.');
  }
  return <><Heading title="Mapping Studio" subtitle="Inspect a sample, preview deterministic transformations, and manage approved versions." />
    <ErrorText error={error || versions.error} />{notice && <p className="notice" role="status">{notice}</p>}
    <Panel title="Sample document" action={<span className="quiet">{assistant.data?.configuredProvider}{assistant.data?.state && ` · ${assistant.data.state.replace(/([a-z])([A-Z])/g, '$1 $2').toLowerCase()}`}</span>}>
      <div className="form-grid">
        <Select label="Partner" value={partnerId} empty="Choose partner" options={(partners.data ?? []).map(p => [p.id, p.name])} onChange={value => {
          setPartnerId(value); setSelected(''); setComparison(''); reset();
          const partner = partners.data?.find(p => p.id === value);
          if (partner) setType(partner.documentTypes[0]);
        }} />
        <Select label="Canonical type" value={type} options={partners.data?.find(p => p.id === partnerId)?.documentTypes ?? docTypes} onChange={value => { setType(value); reset(); }} />
        {browserDemo && <label>Load synthetic sample<select defaultValue="" onChange={event => {
          const sample = samples.find(item => item.id === event.target.value);
          if (!sample) return;
          setPartnerId(sample.partnerId); setType(sample.type); setContent(sample.content); setRules([]); setError(null); reset();
        }}><option value="">Choose sample</option>{samples.map(sample => <option key={sample.id} value={sample.id}>{sample.name}</option>)}</select></label>}
        <label>Load sample file<input type="file" onChange={async e => { const file = e.target.files?.[0]; setError(null);
          if (browserDemo && file && file.size > maxBytes) { setContent(''); reset(); setError(new Error('Browser demo documents are limited to 128 KiB.')); return; }
          setContent(await file?.text() ?? ''); reset(); }} /></label>
        <Select label="Draft input format" value={format} options={formats.slice(0, 3)} onChange={value => { setFormat(value); setPreview(undefined); }} />
        <label className="wide">Sample content<textarea value={content} onChange={e => { setContent(e.target.value); reset(); }} rows={6} spellCheck={false} /></label>
        <div className="actions wide"><button type="button" disabled={!content || pending} onClick={() => void run(async () => {
          const result = await api<Suggestions>('/mappings/suggest', { content, type, partnerId: partnerId || undefined });
          setSchema(result); setFormat(result.format); setPreview(undefined);
          void client.invalidateQueries({ queryKey: ['/assistant/status'] });
        })}><Sparkles size={16} /> Inspect and suggest mappings</button></div>
      </div>
    </Panel>
    {schema && <>
      <div className="equal-grid">
        <Panel title="Source schema"><ul className="paths">{schema.fields.map(field => <li key={field}>{field}{schema.profiles?.find(profile => profile.path === field) && <small className="required-tag">{schema.profiles.find(profile => profile.path === field)?.type}</small>}</li>)}</ul></Panel>
        <Panel title="Canonical targets"><ul className="paths">{schema.targets.map(field => <li key={field}>{field}{schema.required?.includes(field) && <small className="required-tag">Required</small>}</li>)}</ul></Panel>
      </div>
      <Panel title={`${schema.suggestion.provider} suggestions`} action={<button onClick={() => { setOrigin(`${schema.suggestion.provider} draft`); setAssisted(true); setRules(schema.suggestion.suggestions.map(({ source, target, operation, argument }) => ({ source, target, operation, argument }))); setPreview(undefined); }} disabled={schema.format === 'X12'}>Use suggestions</button>}>
        {schema.suggestion.fallbackReason && <p className="inside quiet" role="status">{schema.suggestion.fallbackReason}</p>}
        <p className="inside">Review required. Missing fields {schema.suggestion.missing.join(', ') || 'none'}. Ambiguous fields {schema.suggestion.ambiguous.join(', ') || 'none'}.</p>
        {schema.suggestion.warnings.length > 0 && <p className="inside">{schema.suggestion.warnings.join(' · ')}</p>}
        <ul className="activity-list">{schema.suggestion.suggestions.map(s => <li key={s.target}><strong>{s.source} → {s.target}</strong><span>{s.operation}{s.sourceType && s.targetType ? ` · ${s.sourceType} → ${s.targetType}` : ''} · {s.explanation}{s.confidence === null ? '' : ` · ${Math.round(s.confidence * 100)}% confidence`}</span></li>)}</ul>
      </Panel>
    </>}
    <Panel title="Transformation rules" action={<div className="actions"><span className="quiet">{origin}</span><button onClick={() => { setOrigin('Manually edited draft'); setRules([...rules, { source: '', target: '', operation: 'copy' }]); setPreview(undefined); }}><Plus size={16} /> Add rule</button></div>}>
      {!rules.length && <Empty>Add a rule or use the suggested rules.</Empty>}
      <datalist id="source-fields">{schema?.fields.map(field => <option key={field} value={field} />)}</datalist>
      <datalist id="target-fields">{schema?.targets.map(field => <option key={field} value={field} />)}</datalist>
      {rules.map((rule, index) => <div className="rule" key={index}><div className="mapping-link wide"><code>{rule.source || (rule.default ? 'Explicit default' : 'Choose source')}</code><span aria-hidden="true">→</span><code>{rule.target || 'Choose target'}</code></div>
        <label>Source<input list="source-fields" value={rule.source ?? ''} onChange={e => change(index, { source: e.target.value || null })} /></label>
        <label>Target<input list="target-fields" value={rule.target} onChange={e => change(index, { target: e.target.value })} /></label>
        <Select label="Operation" value={rule.operation} options={operations} onChange={operation => change(index, { operation })} />
        <label>Argument<input value={rule.argument ?? ''} placeholder={rule.operation === 'date' ? 'yyyy-MM-dd' : ''} onChange={e => change(index, { argument: e.target.value || undefined })} /></label>
        <label>Default<input value={rule.default ?? ''} onChange={e => change(index, { default: e.target.value || undefined })} /></label>
        <label className="check"><input type="checkbox" checked={rule.required ?? false} onChange={e => change(index, { required: e.target.checked })} /> Required</label>
        <button aria-label={`Remove rule ${index + 1}`} onClick={() => { setOrigin('Manually edited draft'); setRules(rules.filter((_, i) => i !== index)); setPreview(undefined); }}><Trash2 size={16} /></button>
      </div>)}
      <div className="actions inside">
        <button disabled={pending || !content || !rules.length} onClick={() => void run(async () => { setPreview(JSON.stringify(await api('/mappings/preview', { type, content, rules }), null, 2)); })}>Preview output</button>
        <button className="primary" disabled={pending || !partnerId || !rules.length || !preview} onClick={() => void run(async () => {
          const version = await api<Version>('/mappings', { partnerId, type, format, rules, content, assisted }); setSelected(version.id); setNotice('Draft saved.');
          await client.invalidateQueries({ queryKey: [versionPath] });
        })}>Save draft</button>
      </div>
      {preview && <pre>{preview}</pre>}
    </Panel>
    <Panel title="Mapping versions">
      {versions.data?.length ? <div className="table-wrap" role="region" aria-label="Mapping versions table" tabIndex={0}><table><thead><tr><th>Document</th><th>Version created</th><th>State</th><th>Actions</th></tr></thead><tbody>{versions.data.map(version =>
        <tr key={version.id}><td>{version.type} · {version.format}</td><td>{date(version.createdAt)}</td><td><Badge state={version.active ? 'Active' : version.state} /></td>
          <td><div className="actions"><button onClick={() => { setSelected(version.id); setPartnerId(version.partnerId); setType(version.type); setFormat(version.format); setRules(JSON.parse(version.rules)); setAssisted(false); setOrigin(version.active ? 'Active approved version' : `${version.state} version`); reset(); }}>Inspect</button>
            {admin && version.state === 'Draft' && <><button disabled={pending} onClick={() => void run(() => decision(version.id, 'approve'))}>Approve</button><button disabled={pending} onClick={() => void run(() => decision(version.id, 'reject'))}>Reject</button></>}
            {admin && version.state === 'Approved' && !version.active && <button disabled={pending} onClick={() => void run(() => decision(version.id, 'rollback'))}>Restore</button>}
          </div></td></tr>)}</tbody></table></div> : <Empty>{versions.isPending ? 'Loading versions…' : 'No mapping versions saved.'}</Empty>}
    </Panel>
    {left && <Panel title="Approval history">
      <div className="inside"><Select label="Compare with version" value={comparison} empty="Choose a version" options={(versions.data ?? []).filter(v => v.id !== selected && v.type === left.type && v.format === left.format).map(v => [v.id, date(v.createdAt)])} onChange={setComparison} /></div>
      {right && <div className="equal-grid inside"><pre><GitCompare size={16} />{JSON.stringify(JSON.parse(left.rules), null, 2)}</pre><pre>{JSON.stringify(JSON.parse(right.rules), null, 2)}</pre></div>}
      <ErrorText error={history.error} /><ul className="activity-list">{history.data?.map(item => <li key={item.id}><strong>{item.action}</strong><span>{item.actor} · {date(item.createdAt)}</span></li>)}</ul>
    </Panel>}
  </>;
}
