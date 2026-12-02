import { useState } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import { Download, Plus } from 'lucide-react';
import { Link } from 'react-router-dom';
import { DownloadLink } from './demo/download';
import { maxBytes } from './demo/documents';
import { api, browserDemo, docTypes, formats, type Partner, useApi, words } from './api';
import { Badge, Empty, ErrorText, Heading, Loading, Panel, Select } from './ui';

const blank: Partner = { id: '', name: '', code: '', contact: '', type: 'Retailer', active: false,
  documentTypes: ['PurchaseOrder'], inputFormat: null, outputFormat: 'Json', protocol: 'Rest', endpointKey: null, requiredFields: [] };

export function Partners({ admin }: { admin: boolean }) {
  const partners = useApi<Partner[]>('/partners');
  const client = useQueryClient();
  const [search, setSearch] = useState('');
  const stats = useApi<{ partners: { id: string; count: number }[] }>('/dashboard/partner-counts');
  const [editing, setEditing] = useState<Partner | null>(null);
  const [step, setStep] = useState(1);
  const [sample, setSample] = useState('');
  const [sampleType, setSampleType] = useState('');
  const [testId, setTestId] = useState('');
  const test = useApi<{ transaction: { status: string } }>(`/transactions/${testId}`, true, Boolean(testId));
  const [notice, setNotice] = useState('');
  const [error, setError] = useState<unknown>();
  const [pending, setPending] = useState(false);

  function start(partner: Partner) {
    setEditing(partner); setStep(1); setError(null); setTestId(''); setSample(''); setSampleType('');
  }
  function patch(value: Partial<Partner>) { setEditing(current => current ? { ...current, ...value } : current); }
  async function save(active = editing?.active ?? false, next?: number) {
    if (!editing) return;
    setPending(true); setError(null);
    try {
      const { id, ...input } = editing;
      const result = await api<Partner>(id ? `/partners/${id}` : '/partners', { ...input, active }, id ? 'PUT' : 'POST');
      setEditing(next ? result : null);
      if (!next) setNotice(result.active ? 'Active partner saved.' : 'Partner saved as inactive.');
      if (next) setStep(next);
      await client.invalidateQueries({ queryKey: ['/partners'] });
    } catch (failure) { setError(failure); } finally { setPending(false); }
  }
  const testType = sampleType || editing?.documentTypes[0] || '';
  const testPassed = ['Processed', 'DeliveryPending', 'Delivered'].includes(test.data?.transaction.status ?? '');
  const visible = (partners.data ?? []).filter(p => [p.name, p.code, p.type, p.protocol].some(value => value.toLowerCase().includes(search.trim().toLowerCase())));
  return <><Heading title="Trading partners" subtitle="Manage partner profiles, document agreements, and onboarding." action={admin && <button className="primary" onClick={() => start(blank)}><Plus size={17} /> Onboard partner</button>} />
    {notice && <p className="notice" role="status">{notice}</p>}
    {editing && <Panel title={editing.id ? `Configure ${editing.name}` : 'New partner onboarding'} action={<button onClick={() => setEditing(null)}>Close</button>}>
      <ol className="steps" aria-label="Onboarding progress">{['Partner', 'Communication', 'Documents', 'Sample', 'Suggestions', 'Approval', 'Test', 'Activate'].map((name, index) =>
        <li key={name} aria-current={step === index + 1 ? 'step' : undefined}>{index + 1}. {name}</li>)}</ol>
      <form className="form-grid" onSubmit={event => {
        event.preventDefault();
        if (step === 3) void save(editing.active, 4);
        else if (step === 8) void save(true);
        else setStep(step + 1);
      }}>
        {step === 1 && <>
          <label>Company name<input required maxLength={120} value={editing.name} onChange={e => patch({ name: e.target.value })} /></label>
          <label>Partner code<input required pattern="[A-Za-z0-9-]+" maxLength={40} value={editing.code} onChange={e => patch({ code: e.target.value })} /></label>
          <Select label="Partner type" value={editing.type} options={['Retailer', 'Supplier', 'Carrier', 'Warehouse']} onChange={type => patch({ type })} />
          {!browserDemo && <label>Contact<input value={editing.contact} maxLength={160} onChange={e => patch({ contact: e.target.value })} /></label>}
        </>}
        {step === 2 && <>
          <Select label="Communication protocol" value={editing.protocol} options={browserDemo ? [['Rest', 'Browser upload']] : ['Rest', 'Sftp', 'Blob']} onChange={protocol => patch({ protocol })} />
          {editing.protocol === 'Sftp' && <label>SFTP profile<input required value={editing.endpointKey ?? ''} onChange={e => patch({ endpointKey: e.target.value })} /></label>}
          <Select label="Input format" value={editing.inputFormat ?? ''} empty="Auto-detect" options={formats} onChange={inputFormat => patch({ inputFormat: inputFormat || null })} />
          <Select label="Output format" value={editing.outputFormat} options={browserDemo ? ['Json'] : formats.slice(0, 3)} onChange={outputFormat => patch({ outputFormat })} />
        </>}
        {step === 3 && <>
          <fieldset><legend>Supported documents</legend>{docTypes.map(type => <label className="check" key={type}><input type="checkbox" checked={editing.documentTypes.includes(type)}
            onChange={e => patch({ documentTypes: e.target.checked ? [...editing.documentTypes, type] : editing.documentTypes.filter(t => t !== type) })} />{words(type)}</label>)}</fieldset>
          {!browserDemo && <label>Extra required canonical paths<input value={editing.requiredFields.join(',')} onChange={e => patch({ requiredFields: e.target.value.split(',') })} placeholder="buyerId,currency" /></label>}
        </>}
        {step === 4 && <><Select label="Sample document type" value={testType} options={editing.documentTypes} onChange={type => { setSampleType(type); setTestId(''); }} />
          <label>Sample file<input required type="file" onChange={async e => { setTestId(''); setError(null); const file = e.target.files?.[0];
            if (browserDemo && file && file.size > maxBytes) { setSample(''); setError(new Error('Browser demo documents are limited to 128 KiB.')); return; }
            setSample(await file?.text() ?? ''); }} /></label></>}
        {step === 5 && <div className="wide"><p>Use Mapping Studio to extract fields and request suggestions. Keep this page open to continue testing.</p>
          <Link className="button" target="_blank" to={`/mappings?partner=${editing.id}&type=${testType}`} onClick={() => sessionStorage.setItem(browserDemo ? 'syncforge.browser.sample' : 'syncforge.sample', sample)}>Open Mapping Studio</Link></div>}
        {step === 6 && <div className="wide"><p>Preview the sample and approve the mapping in Mapping Studio. X12 partners use the configured 004010 parser.</p>
          <DownloadLink className="button" path={`/partners/${editing.id}/guide`} filename="syncforge-integration-guide.txt"><Download size={16} /> Download integration guide</DownloadLink></div>}
        {step === 7 && <div className="wide"><button type="button" disabled={pending || !sample} onClick={async () => {
          setPending(true); setError(null);
          try { const result = await api<{ id: string }>('/transactions/ingest', { partnerId: editing.id, type: testType, content: sample, test: true }); setTestId(result.id); }
          catch (failure) { setError(failure); } finally { setPending(false); }
        }}>Run sample integration</button> {testId && <Link to={`/transactions/${testId}`}>{words(test.data?.transaction.status ?? 'Received')}</Link>}</div>}
        {step === 8 && <p className="wide">Activate this partner to enable inbound exchange.</p>}
        <div className="actions wide">
          {step > 1 && <button type="button" onClick={() => setStep(step - 1)}>Back</button>}
          <button className="primary" disabled={pending || !editing.documentTypes.length || (step === 7 && !testPassed)}>{step === 8 ? 'Activate partner' : step === 3 ? 'Save and continue' : 'Continue'}</button>
          {step <= 3 && editing.id && <button type="button" disabled={pending} onClick={() => void save(!editing.active)}>{editing.active ? 'Deactivate partner' : 'Save and activate'}</button>}
        </div>
        <ErrorText error={error || test.error} />
      </form>
    </Panel>}
    <Panel title="Partner directory"><div className="filters"><label>Search trading partners<input value={search} onChange={e => setSearch(e.target.value)} placeholder="Name, code, type or protocol" /></label></div><ErrorText error={partners.error || stats.error} />
      {visible.length ? <div className="table-wrap" role="region" aria-label="Trading partner directory table" tabIndex={0}><table><thead><tr><th>Company</th><th>Type</th><th>Protocol</th><th>Documents</th><th>Formats</th><th>Transactions</th><th>Status</th><th>Actions</th></tr></thead><tbody>
        {visible.map(partner => <tr key={partner.id}><td><strong>{partner.name}</strong><small className="quiet">{partner.code}{partner.code.startsWith('DEMO-') ? ' · Demo' : ''}</small></td><td>{partner.type}</td><td>{partner.protocol.toUpperCase()}</td><td>{partner.documentTypes.map(words).join(', ')}</td><td>{partner.inputFormat?.toUpperCase() ?? 'Auto-detect'} → {partner.outputFormat.toUpperCase()}{partner.endpointKey && <small className="quiet">Profile {partner.endpointKey}</small>}</td><td>{stats.data ? stats.data.partners?.find(item => item.id === partner.id)?.count ?? 0 : '—'}</td><td><Badge state={partner.active ? 'Active' : 'Inactive'} /></td><td><div className="actions">{admin && <button onClick={() => start(partner)}>Edit</button>}<DownloadLink path={`/partners/${partner.id}/guide`} filename="syncforge-integration-guide.txt">Guide</DownloadLink></div></td></tr>)}
      </tbody></table></div> : partners.isPending ? <Loading label="Loading trading partners…" /> : <Empty>{search ? 'No matching trading partners.' : 'No partners configured.'}</Empty>}
    </Panel>
  </>;
}
