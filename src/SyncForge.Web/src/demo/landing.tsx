import { useState } from 'react';
import { Activity, Braces, Database, FileCheck2, Files, GitFork, Github, ShieldCheck, Workflow } from 'lucide-react';
import './landing.css';

const source = 'https://github.com/AnujVakil/syncforge-ai';
const steps = [
  { title: 'Receive', icon: Files, copy: 'Accept purchase orders, advance ship notices, invoices and acknowledgments in X12 or structured files.' },
  { title: 'Validate', icon: FileCheck2, copy: 'Check the source document and surface validation issues with evidence and a corrective action.' },
  { title: 'Transform', icon: GitFork, copy: 'Apply reviewed mappings to turn partner-specific fields into a consistent canonical record.' },
  { title: 'Monitor', icon: Activity, copy: 'Track outcomes and processing attempts, then replay eligible failures from the transaction record.' },
];

export function Landing() {
  const [selected, setSelected] = useState(0);
  const demo = import.meta.env.BASE_URL + 'demo/';
  return <div className="portfolio">
    <header className="portfolio-nav"><div className="portfolio-wrap">
      <a href={import.meta.env.BASE_URL} className="brand"><span><Workflow size={22} /></span><div>SyncForge <b>AI</b></div></a>
      <a className="portfolio-source" href={source}><Github size={18} /> GitHub source</a>
    </div></header>
    <main className="portfolio-wrap portfolio-content">
      <section className="portfolio-hero">
        <div>
          <p className="portfolio-label">B2B integration and EDI</p>
          <h1>From partner files to actionable records.</h1>
          <p>SyncForge AI gives integration teams one workspace to onboard trading partners, map incompatible document formats, and recover failed transactions.</p>
          <div className="portfolio-actions"><a className="button primary" href={demo}>Explore Interactive Demo</a><a className="button" href={source}><Github size={17} /> View source code</a></div>
          <p className="portfolio-meta"><ShieldCheck size={16} /> Synthetic data. No login. Processing stays in your browser.</p>
        </div>
        <section className="portfolio-console" aria-label="Integration pipeline example">
          <div className="portfolio-console-header"><Workflow size={18} /> Integration pipeline</div>
          <div className="portfolio-step-list" aria-label="Select a pipeline stage">
            {steps.map(({ title, icon: Icon }, i) => <button key={title} aria-pressed={i === selected} onClick={() => setSelected(i)}>
              <Icon size={18} /> {title}
            </button>)}
          </div>
          <div className="portfolio-stage"><strong>{steps[selected].title}</strong><p>{steps[selected].copy}</p></div>
          <div className="portfolio-code"><span>Synthetic canonical record</span><pre>{'{\n  "orderId": "PO-DEMO-100",\n  "currency": "USD",\n  "lines": [{ "productId": "PAPER-A4", "quantity": 12 }]\n}'}</pre></div>
        </section>
      </section>
      <section className="portfolio-workflows">
        <h2>Explore a real integration workflow</h2>
        <div>
          <article><Files size={24} /><h3>Process partner documents</h3><p>Load a synthetic file or a local sample. Inspect the original, the validation result, and the canonical output for JSON, XML, CSV, and supported ANSI X12 documents.</p></article>
          <article><GitFork size={24} /><h3>Review a mapping</h3><p>Inspect field suggestions from deterministic rules, preview output, and approve a version before replaying a document that needs it.</p></article>
          <article><Activity size={24} /><h3>Diagnose and replay</h3><p>Review processing attempts, request a rule-based explanation, and see transaction counts and audit history change as you work.</p></article>
        </div>
      </section>
      <section className="portfolio-architecture">
        <h2>Full platform architecture</h2>
        <div className="portfolio-architecture-flow" aria-label="Portal, API, SQL outbox and worker">
          <span><Braces size={19} /> React · TypeScript</span><span><Workflow size={19} /> ASP.NET Core · C#</span><span><Database size={19} /> SQL Server · Outbox</span><span><Activity size={19} /> Azure Functions · Queue</span>
        </div>
        <p>The repository contains the enterprise implementation, including Azure Blob Storage, SFTP transport and OpenAI integration. This GitHub Pages demo runs validation, transformations, rule-based assistance and replay locally. Server work, delivery and hosted inference are outside the browser workspace.</p>
        <a href={source + '/blob/main/docs/ARCHITECTURE.md'}>Read the architecture documentation</a>
      </section>
    </main>
    <footer className="portfolio-footer"><div className="portfolio-wrap"><span>SyncForge AI · MIT licensed</span><a href={demo}>Open the browser workspace</a></div></footer>
  </div>;
}
