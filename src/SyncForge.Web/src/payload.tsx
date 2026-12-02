import { useState } from 'react';
import { Copy } from 'lucide-react';

export function ediSegments(source: string) {
  const text = source.trim();
  if (!text.startsWith('ISA') || text.length < 106) return null;
  const element = text[3], segment = text[105];
  if (element === segment || /[a-z0-9\s]/i.test(element + segment)) return null;
  return text.split(segment).map(row => row.trim()).filter(Boolean).map(row => row.split(element));
}

export function csvRows(source: string, limit = 250) {
  const rows: string[][] = [];
  let row: string[] = [], field = '', quoted = false;
  for (let i = 0; i < source.length && rows.length < limit; i++) {
    const char = source[i];
    if (char === '"' && quoted && source[i + 1] === '"') { field += '"'; i++; }
    else if (char === '"' && (quoted || field.length === 0)) quoted = !quoted;
    else if (!quoted && char === ',') { row.push(field); field = ''; }
    else if (!quoted && (char === '\r' || char === '\n')) {
      if (char === '\r' && source[i + 1] === '\n') i++;
      row.push(field); rows.push(row); row = []; field = '';
    } else field += char;
  }
  if (quoted) return null;
  if (rows.length < limit && (row.length || field.length)) rows.push([...row, field]);
  return rows.length > 0 && rows.every(item => item.length === rows[0].length) ? rows : null;
}

const segmentNames: Record<string, string> = {
  ISA: 'Interchange header', GS: 'Functional group header', ST: 'Transaction header', SE: 'Transaction trailer',
  GE: 'Group trailer', IEA: 'Interchange trailer', BEG: 'Purchase order header', PO1: 'Purchase order line',
  BSN: 'Shipment header', HL: 'Hierarchical level', LIN: 'Item identification', SN1: 'Item quantity',
  PRF: 'Purchase order reference', TD5: 'Carrier details', BIG: 'Invoice header', IT1: 'Invoice line',
  TDS: 'Invoice total', AK1: 'Acknowledged group', AK2: 'Acknowledged transaction', AK5: 'Transaction outcome',
  AK9: 'Group outcome', CTT: 'Transaction totals', N1: 'Party identification', REF: 'Reference',
};

export function CopyText({ value, label }: { value: string; label: string }) {
  const [feedback, setFeedback] = useState('');
  return <><button onClick={async () => {
    try { await navigator.clipboard.writeText(value); setFeedback('Copied'); }
    catch { setFeedback('Clipboard unavailable'); }
  }}><Copy size={15} />{label}</button><span role="status" className="quiet">{feedback}</span></>;
}

export function PayloadViewer({ source, formatted, format }: { source: string; formatted: string; format?: string }) {
  const [structured, setStructured] = useState(true);
  const rows = format === 'X12' ? ediSegments(source) : null;
  const csv = format === 'Csv' ? csvRows(source) : null;
  const tokens = formatted.length > 150_000 ? [formatted] : formatted.split(/("(?:\\.|[^"\\])*"|<[^>]+>|\b(?:true|false|null)\b)/g);
  return <>
    {(rows || csv) && <div className="inside actions" aria-label="Payload view">
      <button aria-pressed={structured} onClick={() => setStructured(true)}>{rows ? 'Segments' : 'Table'}</button>
      <button aria-pressed={!structured} onClick={() => setStructured(false)}>Raw text</button>
    </div>}
    {rows && structured ? <div className="table-wrap payload-table" tabIndex={0} role="region" aria-label="EDI segments">
      <table><thead><tr><th scope="col">Line</th><th scope="col">Segment</th><th scope="col">Elements</th></tr></thead>
      <tbody>{rows.slice(0, 250).map(([id, ...elements], i) => <tr key={i}><td className="quiet">{i + 1}</td>
        <td><strong className="mono">{id}</strong><small className="quiet">{segmentNames[id] ?? 'Data segment'}</small></td>
        <td className="elements">{elements.map((value, n) => <span key={n}><small>{id}{String(n + 1).padStart(2, '0')}</small>{value.trim() || '—'}</span>)}</td></tr>)}</tbody></table>{rows.length > 250 && <p className="inside quiet">Showing the first 250 segments. Raw text and download include the complete document.</p>}
    </div> : csv && structured ? <div className="table-wrap payload-table" tabIndex={0} role="region" aria-label="CSV preview">
      <table><thead><tr>{csv[0].map((header, i) => <th key={i} scope="col">{header}</th>)}</tr></thead>
        <tbody>{csv.slice(1).map((record, i) => <tr key={i}>{record.map((field, n) => <td key={n}>{field}</td>)}</tr>)}</tbody>
      </table>{csv.length >= 250 && <p className="inside quiet">Showing up to 249 data rows. Raw text and download include the complete document.</p>}
    </div> : <pre tabIndex={0} aria-label="Document text">{format === 'Json' || format === 'Xml'
      ? tokens.map((part, i) => i % 2 ? <span className="syntax" key={i}>{part}</span> : part)
      : formatted}</pre>}
  </>;
}
