import type { ReactNode } from 'react';
import { AlertCircle, Inbox } from 'lucide-react';
import { failure, success, words } from './api';

export function Heading({ title, subtitle, action }: { title: string; subtitle?: string; action?: ReactNode }) {
  return <header className="page-heading"><div><h1>{title}</h1>{subtitle && <p>{subtitle}</p>}</div>{action}</header>;
}
export function Panel({ title, action, children }: { title: string; action?: ReactNode; children: ReactNode }) {
  return <section className="panel"><header><h2>{title}</h2>{action}</header>{children}</section>;
}
export function Badge({ state }: { state: string }) {
  return <span className={`badge ${failure(state) || state === 'Rejected' ? 'bad' : success(state) || ['Active', 'Approved'].includes(state) ? 'good' : ''}`}><i />{words(state)}</span>;
}
export function Empty({ children }: { children: ReactNode }) {
  return <div className="empty"><Inbox size={23} />{children}</div>;
}
export function ErrorText({ error }: { error: unknown }) {
  return error ? <div className="error" role="alert"><AlertCircle size={17} />{error instanceof Error ? error.message : String(error)}</div> : null;
}
export function Select({ label, value, options, onChange, empty }: {
  label: string; value: string; options: (string | [string, string])[]; onChange: (value: string) => void; empty?: string;
}) {
  return <label>{label}<select value={value} onChange={e => onChange(e.target.value)}>
    {empty && <option value="">{empty}</option>}
    {options.map(item => { const [key, text] = typeof item === 'string' ? [item, words(item)] : item; return <option key={key} value={key}>{text}</option>; })}
  </select></label>;
}

export function Loading({ label }: { label: string }) {
  return <div className="loading" role="status"><span>{label}</span><i /><i /><i /></div>;
}
