import { useEffect, useState } from 'react';
import { createRoot } from 'react-dom/client';
import { BrowserRouter, HashRouter, Link, NavLink, Navigate, Route, Routes, useLocation } from 'react-router-dom';
import { QueryClient, QueryClientProvider, useQueryClient } from '@tanstack/react-query';
import { Activity, ArrowLeftRight, Blocks, ChartNoAxesCombined, CircleAlert, FileStack, GitFork, LayoutDashboard, LogOut, PanelLeftClose, PanelLeftOpen, Settings, ShieldCheck, Sparkles, Workflow } from 'lucide-react';
import { api, ApiError, browserDemo, type Audit, date, type Session, useApi } from './api';
import { Empty, ErrorText, Heading, Loading, Panel, Select } from './ui';
import { Dashboard } from './overview';
import { Transactions, TransactionDetail } from './transactions';
import { Partners } from './partners';
import { Studio } from './studio';
import './styles.css';

const nav = [
  ['/', 'Overview', LayoutDashboard], ['/transactions', 'Transactions', ArrowLeftRight],
  ['/partners', 'Trading Partners', Blocks], ['/mappings', 'Mapping Studio', GitFork],
  ['/documents', 'Document Explorer', FileStack], ['/failed', 'Failed Transactions', CircleAlert],
  ['/diagnostics', browserDemo ? 'Diagnostics' : 'AI Diagnostics', Sparkles], ['/analytics', 'Analytics', ChartNoAxesCombined],
  ['/audit', 'Audit Logs', ShieldCheck], ['/settings', 'Settings', Settings],
] as const;

function App() {
  const session = useApi<Session | null>('/auth/session');
  const client = useQueryClient();
  const location = useLocation();
  const [collapsed, setCollapsed] = useState(() => localStorage.getItem('syncforge.sidebar') === 'collapsed');
  const health = useApi<{ status: string }>('/health', 30_000, Boolean(session.data));
  useEffect(() => {
    function expireSession() {
      client.setQueryData(['/auth/session'], null);
      client.removeQueries({ predicate: query => query.queryKey[0] !== '/auth/session' });
    }
    window.addEventListener('syncforge:session-expired', expireSession);
    return () => window.removeEventListener('syncforge:session-expired', expireSession);
  }, [client]);
  function toggleSidebar() {
    localStorage.setItem('syncforge.sidebar', collapsed ? 'expanded' : 'collapsed');
    setCollapsed(!collapsed);
  }
  if (session.isPending) return <div className="login-shell">Checking session…</div>;
  if (!session.data && session.error && !(session.error instanceof ApiError && session.error.status === 401)) {
    return <div className="login-shell"><section className="login panel">
      <h1>Workspace unavailable</h1><ErrorText error={session.error} />
      <button className="primary" onClick={() => void session.refetch()}>Try again</button>
    </section></div>;
  }
  if (!session.data) return <SignIn onLogin={user => client.setQueryData(['/auth/session'], user)} />;
  const user = session.data;
  const canManage = browserDemo || user.role === 'Administrator';
  const pageName = nav.find(([path]) => path === location.pathname)?.[1] ?? 'Transaction detail';
  return <div className={`app-shell ${collapsed ? "collapsed" : ""}`}>
    <a className="skip-link" href="#main-content" onClick={browserDemo ? event => {
      event.preventDefault();
      document.getElementById('main-content')?.focus();
    } : undefined}>Skip to content</a>
    <aside className="sidebar"><div className="brand"><span><Workflow size={21} /></span><div>SyncForge <b>AI</b><small>Integration operations</small></div></div>
      <nav id="primary-nav" aria-label="Primary navigation">{nav.map(([path, title, Icon]) =>
        <NavLink key={path} to={path} end={path === '/'} aria-label={title} title={title}><Icon size={17} /><span>{title}</span></NavLink>)}</nav>
      <div className="sidebar-footer"><Activity size={15} /> Operations workspace</div>
    </aside>
    <div className="workspace">
      {browserDemo && <aside className="demo-strip" aria-label="Browser demo notice"><strong>Browser demo</strong><span>Data stays in this browser. Do not upload confidential business information.</span><a href={import.meta.env.BASE_URL}>Project overview</a></aside>}
      <div className="topbar"><div className="top-context"><button className="icon-button" onClick={toggleSidebar} aria-controls="primary-nav" aria-expanded={!collapsed} aria-label={collapsed ? 'Expand navigation' : 'Collapse navigation'}>{collapsed ? <PanelLeftOpen size={18} /> : <PanelLeftClose size={18} />}</button><span><span className="breadcrumb-root">Operations <b>/</b> </span>{pageName}</span></div><div><Link to="/settings" className={`health-link ${health.data?.status === "Healthy" ? "healthy" : ""}`}><i />{browserDemo ? "Local workspace" : health.data?.status === "Healthy" ? "API healthy" : health.isPending ? "Checking API" : "API unavailable"}</Link><span className="avatar">{user.username[0].toUpperCase()}</span><span className="user"><strong>{user.username}</strong><small>{user.role}</small></span>{!browserDemo && <button className="icon-button" aria-label="Sign out" onClick={async () => { await api('/auth/logout', {}); client.clear(); }}><LogOut size={17} /></button>}</div></div>
      <main id="main-content" tabIndex={-1}><Routes>
        <Route path="/" element={<Dashboard />} />
        <Route path="/analytics" element={<Dashboard analytics />} />
        <Route path="/partners" element={<Partners admin={canManage} />} />
        <Route path="/mappings" element={<Studio admin={canManage} />} />
        <Route path="/transactions" element={<Transactions key="transactions" mode="transactions" />} />
        <Route path="/documents" element={<Transactions key="documents" mode="documents" />} />
        <Route path="/failed" element={<Transactions key="failed" mode="failed" />} />
        <Route path="/diagnostics" element={<Transactions key="diagnostics" mode="diagnostics" />} />
        <Route path="/transactions/:id" element={<TransactionDetail />} />
        <Route path="/audit" element={<AuditLog />} />
        <Route path="/settings" element={<SettingsPage user={user} />} />
        <Route path="*" element={<Navigate to="/" replace />} />
      </Routes></main>
    </div>
  </div>;
}

function SignIn({ onLogin }: { onLogin: (session: Session) => void }) {
  const [error, setError] = useState<unknown>();
  const [pending, setPending] = useState(false);
  return <div className="login-shell"><form className="login panel" onSubmit={async event => {
    event.preventDefault(); setPending(true); setError(null);
    const values = Object.fromEntries(new FormData(event.currentTarget));
    try { onLogin(await api<Session>('/auth/login', values)); } catch (failure) { setError(failure); }
    finally { setPending(false); }
  }}>
    <div className="brand"><span><Workflow size={22} /></span><div>SyncForge <b>AI</b></div></div>
    <h1>Sign in</h1><p>Access your integration operations workspace.</p>
    <label>Username<input name="username" autoComplete="username" required /></label>
    <label>Password<input name="password" type="password" autoComplete="current-password" required /></label>
    <ErrorText error={error} /><button className="primary" disabled={pending}>{pending ? 'Signing in…' : 'Sign in'}</button>
  </form></div>;
}

function AuditLog() {
  const [page, setPage] = useState(1);
  const [search, setSearch] = useState('');
  const [category, setCategory] = useState('');
  const params = new URLSearchParams({ page: String(page), search, category });
  const list = useApi<Audit[]>(`/audit-events?${params}`);
  return <><Heading title="Audit Logs" subtitle="Review operator actions and processing events." />
    <Panel title="Activity history"><div className="filters">
      <label>Search audit events<input placeholder="Actor, event, partner or correlation ID" value={search} onChange={e => { setSearch(e.target.value); setPage(1); }} /></label>
      <Select label="Category" options={['Transaction', 'Mapping', 'Partner', 'System']} empty="All categories" value={category} onChange={value => { setCategory(value); setPage(1); }} />
      </div><ErrorText error={list.error} />{list.isPending && <Loading label="Loading audit events…" />}
      {list.data?.length ? <div className="table-wrap" role="region" aria-label="Audit history table" tabIndex={0}><table><thead><tr><th>Event</th><th>Actor</th><th>Partner</th><th>Subject / correlation ID</th><th>Time</th></tr></thead><tbody>
        {list.data.map(item => <tr key={item.id}><td><strong>{item.action}</strong><small className="quiet">{item.category}</small></td><td>{item.actor}</td><td>{item.partner ?? '—'}</td><td className="mono">{item.transactionId ? <Link to={`/transactions/${item.transactionId}`}>{item.subjectId}</Link> : item.subjectId}</td><td>{date(item.createdAt)}</td></tr>)}
      </tbody></table></div> : !list.isPending && <Empty>No activity recorded.</Empty>}
      <div className="pager"><button disabled={page === 1} onClick={() => setPage(page - 1)}>Previous</button><span>Page {page}</span><button disabled={(list.data?.length ?? 0) < 50} onClick={() => setPage(page + 1)}>Next</button></div>
    </Panel></>;
}

function SettingsPage({ user }: { user: Session }) {
  const health = useApi<{ status: string; database: string }>('/health', 30_000);
  const storage = useApi<{blob: string; queue: string}>('/health/storage', 30_000);
  const partners = useApi<unknown[]>('/partners');
  const worker = useApi<{ status: string; heartbeat?: string; dueOutbox: number; deadLetters: number }>(
    '/health/worker', 30_000, user.role === 'Administrator');
  const assistant = useApi<{ configuredProvider: string; fallbackProvider: string; state?: string }>('/assistant/status');
  async function resetDemo() {
    if (!window.confirm('Reset this browser workspace and delete your demo records?')) return;
    (await import('./demo/service')).resetWorkspace();
    sessionStorage.removeItem('syncforge.browser.sample');
    window.location.reload();
  }
  return <><Heading title="Settings" subtitle="Session and service configuration." /><div className="equal-grid">
    <Panel title="Current session"><dl><dt>Username</dt><dd>{user.username}</dd><dt>Role</dt><dd>{user.role}</dd><dt>Partner access</dt><dd>{user.role === 'Administrator' ? 'All partners' : partners.data ? `${partners.data.length} assigned partners` : 'Checking…'}</dd></dl></Panel>
    <Panel title="AI assistance"><ErrorText error={assistant.error} /><dl><dt>Configured provider</dt><dd>{assistant.data?.configuredProvider ?? 'Checking…'}</dd><dt>Provider state</dt><dd>{assistant.data?.state?.replace(/([a-z])([A-Z])/g, '$1 $2').toLowerCase() ?? 'Checking…'}</dd><dt>Fallback</dt><dd>{assistant.data?.fallbackProvider ?? 'Checking…'}</dd></dl></Panel>
    <Panel title="Service health"><dl><dt>Database</dt><dd>{health.data?.database ?? (browserDemo ? 'Browser-local storage' : 'SQL Server')}</dd><dt>Status</dt><dd>{health.data?.status ?? (health.isPending ? 'Checking…' : 'Unavailable')}</dd><dt>{browserDemo ? 'Payload storage' : 'Blob storage'}</dt><dd>{storage.data?.blob ?? 'Checking…'}</dd><dt>{browserDemo ? 'Processing' : 'Processing queue'}</dt><dd>{storage.data?.queue ?? 'Checking…'}</dd></dl>{!browserDemo && <a href="/openapi/v1.json">OpenAPI specification</a>}</Panel>
    {browserDemo && <Panel title="Browser workspace"><div className="inside"><p>Uploads and changes are stored on this device. Reset removes them and restores the synthetic records.</p><button onClick={() => void resetDemo()}>Reset demo data</button></div></Panel>}
    {user.role === 'Administrator' && <Panel title="Worker and backlog">
      <ErrorText error={worker.error} /><dl><dt>Dispatcher heartbeat</dt><dd>{worker.data?.status ?? 'Checking…'}</dd>
      <dt>Last completed dispatch</dt><dd>{worker.data?.heartbeat ? date(worker.data.heartbeat) : '—'}</dd>
      <dt>Due outbox</dt><dd>{worker.data?.dueOutbox ?? '—'}</dd><dt>Dead letters</dt><dd>{worker.data?.deadLetters ?? '—'}</dd></dl>
    </Panel>}
  </div></>;
}

const root = createRoot(document.getElementById('root')!);
const Router = browserDemo ? HashRouter : BrowserRouter;
if (browserDemo && !window.location.pathname.endsWith('/demo/') && !window.location.pathname.endsWith('/demo/index.html')) {
  void import('./demo/landing').then(({ Landing }) => root.render(<Landing />));
} else root.render(
  <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
    <Router><App /></Router>
  </QueryClientProvider>,
);
