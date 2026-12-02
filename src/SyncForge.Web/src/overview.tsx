import { useState } from 'react';
import { Activity, ArrowDownLeft, ArrowRight, ArrowUpRight, CircleAlert, Clock3, Network, Percent } from 'lucide-react';
import { Link } from 'react-router-dom';
import { Bar, BarChart, CartesianGrid, ResponsiveContainer, Tooltip, XAxis, YAxis } from 'recharts';
import { browserDemo, type Paged, type Partner, failure, success, useApi, words } from './api';
import { Empty, ErrorText, Heading, Loading, Panel, Select } from './ui';
import { TransactionTable } from './transactions';

type Summary = { total: number; successful: number; failed: number; pending: number; successRate: number; activePartners: number; averageLatency: number; retries: number; awaitingApproval: number; deliveryFailures: number; demoPartners: number };
type Trends = { trends: { date: string; status: string; count: number }[]; documents: { type: string; count: number }[]; partners: { id?: string; name: string; code?: string; count: number }[] };
const metrics = [
  ['total', 'Total transactions', Activity, ''], ['successful', 'Successful', ArrowUpRight, ''],
  ['failed', 'Failed', CircleAlert, ''], ['pending', 'Pending', Clock3, ''],
  ['successRate', 'Success rate', Percent, '%'], ['activePartners', 'Active partners', Network, ''],
  ['averageLatency', 'Avg. processing', Clock3, ' ms'], ['retries', 'Retries', ArrowDownLeft, ''],
  ['awaitingApproval', 'Awaiting approval', Clock3, ''],
] as const;

export function Dashboard({ analytics = false }: { analytics?: boolean }) {
  const [daysCount, setDaysCount] = useState('30');
  const [partnerId, setPartnerId] = useState('');
  const partners = useApi<Partner[]>('/partners', false, analytics);
  const params = new URLSearchParams({ days: daysCount, partnerId });
  if (!partnerId) params.delete('partnerId');
  const suffix = analytics ? `?${params}` : '';
  const summary = useApi<Summary>(`/dashboard/summary${suffix}`, 15_000);
  const trends = useApi<Trends>(`/dashboard/trends${suffix}`, 15_000);
  const recent = useApi<Paged>('/transactions?size=6', 15_000, !analytics);
  const health = useApi<{ status: string }>('/health', 30_000);
  const storage = useApi<{ blob: string; queue: string }>('/health/storage', 30_000);
  const bad = useApi<Paged>('/transactions?failedOnly=true&size=4', 15_000, !analytics);
  const days: Record<string, { date: string; Successful: number; Failed: number; Pending: number }> = {};
  for (let offset = (analytics ? Number(daysCount) : 30) - 1; offset >= 0; offset--) {
    const day = new Date();
    day.setUTCDate(day.getUTCDate() - offset);
    const date = day.toISOString().slice(0, 10);
    days[date] = { date, Successful: 0, Failed: 0, Pending: 0 };
  }
  for (const row of trends.data?.trends ?? []) {
    const day = days[row.date.slice(0, 10)];
    if (day) day[success(row.status) ? 'Successful' : failure(row.status) ? 'Failed' : 'Pending'] += row.count;
  }
  const records = Object.values(days);
  return <>
    <Heading title={analytics ? 'Analytics' : 'Operations overview'} subtitle="Monitor document exchange, processing outcomes, and partner activity." action={<Link className="button" to="/transactions">View transactions <ArrowRight size={16} /></Link>} />
    {analytics && <Panel title="Reporting scope"><div className="filters">
      <Select label="Reporting period" value={daysCount} onChange={setDaysCount} options={['7', '30', '90'].map(value => [value, `Last ${value} days`])} />
      <Select label="Trading partner" empty="All visible partners" value={partnerId} onChange={setPartnerId} options={(partners.data ?? []).map(p => [p.id, p.name])} />
    </div></Panel>}
    {!browserDemo && !analytics && Boolean(summary.data?.demoPartners) && <p className="quiet analytics-context">Includes activity from partners labeled Demo.</p>}
    <ErrorText error={summary.error || trends.error || partners.error} />
    {!browserDemo && analytics && summary.data && <p className="quiet analytics-context">{summary.data.deliveryFailures} transactions with a current delivery issue</p>}
    <div className="metrics">{metrics.map(([key, title, Icon, unit]) => <div className="metric" key={key}><div><span>{title}</span><Icon size={18} /></div><strong>{summary.data ? summary.data[key].toLocaleString(undefined, { maximumFractionDigits: 1 }) + unit : '—'}</strong></div>)}</div>
    <div className="chart-grid">
      <Panel title="Transaction volume" action={<span className="quiet">Last {analytics ? daysCount : '30'} days · UTC</span>}>
        {trends.data?.trends.length ? <><div className="chart"><ResponsiveContainer width="100%" height="100%"><BarChart data={records} margin={{ top: 12, right: 14, left: -24, bottom: 6 }}>
          <CartesianGrid vertical={false} stroke="#e6edf1" /><XAxis dataKey="date" tickFormatter={value => value.slice(5)} tickLine={false} minTickGap={22} /><YAxis allowDecimals={false} tickLine={false} />
          <Tooltip cursor={{ fill: "#edf3f6" }} /><Bar dataKey="Successful" stackId="volume" fill="#16847f" maxBarSize={22} isAnimationActive={false} /><Bar dataKey="Failed" stackId="volume" fill="#c75851" maxBarSize={22} isAnimationActive={false} /><Bar dataKey="Pending" stackId="volume" fill="#476bb7" maxBarSize={22} isAnimationActive={false} />
        </BarChart></ResponsiveContainer></div><div className="legend" aria-label="Chart legend">
          <span><i style={{ background: '#16847f' }} />Successful</span><span><i style={{ background: '#c75851' }} />Failed</span><span><i style={{ background: '#476bb7' }} />Pending</span>
        </div></> : trends.isPending ? <Loading label="Loading activity…" /> : <Empty>No transactions in this period.</Empty>}
      </Panel>
      <Panel title="Document distribution">
        {trends.data?.documents.length ? <div className="bars">{trends.data.documents.map(item => <div key={item.type}><div><span>{words(item.type)}</span><b>{item.count}</b></div><progress value={item.count} max={summary.data?.total || item.count} /></div>)}</div> : <Empty>No documents processed yet.</Empty>}
      </Panel>
    </div>
    <div className="chart-grid">
      <Panel title="Partner activity">
        {trends.data?.partners.length ? <ul className="activity-list">{trends.data.partners.map((partner, index) => <li key={partner.id ?? index}><div>{partner.name}{partner.code && <small className="partner-code">{partner.code}</small>}</div><strong>{partner.count}</strong></li>)}</ul> : <Empty>No partner activity.</Empty>}
      </Panel>
      <Panel title="System health"><div className="health"><span className={health.data ? 'online' : ''} /><strong>{browserDemo ? 'Browser workspace' : 'API and SQL Server'}</strong><small>{health.data?.status ?? (health.isPending ? 'Checking…' : 'Unavailable')}</small></div><dl><dt>{browserDemo ? 'Payload storage' : 'Payload blobs'}</dt><dd>{storage.data?.blob ?? (storage.isPending ? 'Checking…' : 'Unavailable')}</dd>
      <dt>{browserDemo ? 'Processing' : 'Processing queue'}</dt><dd>{storage.data?.queue ?? (storage.isPending ? 'Checking…' : 'Unavailable')}</dd></dl></Panel>
    </div>
    {!analytics && <>
      <Panel title="Recent transactions" action={<Link to="/transactions">See all <ArrowRight size={15} /></Link>}><ErrorText error={recent.error} /><TransactionTable items={recent.data?.items ?? []} loading={recent.isPending} /></Panel>
      <Panel title="Recent failures and review" action={<Link to="/failed">Review failures <ArrowRight size={15} /></Link>}><ErrorText error={bad.error} /><TransactionTable items={bad.data?.items ?? []} loading={bad.isPending} /></Panel>
    </>}
  </>;
}
