import type { Rule } from '../api';

export const maxBytes = 128 * 1024;
type Row = Record<string, unknown>;
const unsafe = new Set(['__proto__', 'constructor', 'prototype']);
const required: Record<string, string[]> = {
  PurchaseOrder: ['orderId', 'orderDate', 'lines[].productId', 'lines[].quantity', 'lines[].unitPrice'],
  Shipment: ['shipmentId', 'orderId', 'shipmentDate', 'items[].productId', 'items[].quantity'],
  Invoice: ['invoiceId', 'orderId', 'invoiceDate', 'total'],
  Acknowledgment: ['groupControl', 'transactionControl', 'accepted'],
};
const optional: Record<string, string[]> = {
  PurchaseOrder: ['buyerId', 'supplierId', 'currency', 'total', 'lines[].amount'],
  Shipment: ['carrier', 'trackingNumber', 'status'],
  Invoice: ['currency', 'tax', 'lines[].productId', 'lines[].quantity', 'lines[].unitPrice'],
  Acknowledgment: [],
};
export class DocumentIssue extends Error {
  constructor(public readonly code: string, public readonly field: string, message: string) { super(message); }
}
function invalid(code: string, field: string, message: string): never { throw new DocumentIssue(code, field, message); }
export function checkSize(content: string) {
  if (!content.trim()) invalid('parse.empty', '', 'Provide a document.');
  if (new TextEncoder().encode(content).length > maxBytes) invalid('upload.limit', '', 'Browser demo documents are limited to 128 KiB.');
}
function object(value: unknown): value is Row {
  return Boolean(value) && typeof value === 'object' && !Array.isArray(value);
}
function guard(value: unknown, depth = 0, budget = { nodes: 0 }) {
  if (++budget.nodes > 8000 || depth > 24) invalid('parse.limit', '', 'Document exceeds the browser structure limit.');
  if (Array.isArray(value)) for (const child of value) guard(child, depth + 1, budget);
  if (object(value)) for (const [key, child] of Object.entries(value)) {
    if (unsafe.has(key) || !/^[A-Za-z0-9_-]{1,100}$/.test(key)) invalid('parse.field', '', 'The document has an unsupported field name.');
    guard(child, depth + 1, budget);
  }
}
function xml(node: Element, depth = 0): unknown {
  if (depth > 24) invalid('parse.limit', '', 'XML exceeds the nesting limit.');
  const children = Array.from(node.children);
  if (!children.length) return node.textContent ?? '';
  const groups = new Map<string, unknown[]>();
  for (const child of children) {
    const name = child.localName;
    const values = groups.get(name) ?? [];
    values.push(xml(child, depth + 1));
    groups.set(name, values);
  }
  return Object.fromEntries([...groups].map(([key, values]) => [key,
    values.length > 1 || ['items', 'lines'].includes(key) ? values : values[0]]));
}
function csv(text: string) {
  const rows: string[][] = [];
  let row: string[] = [], value = '', state: 'plain' | 'quoted' | 'closed' = 'plain';
  function cell() { row.push(value); value = ''; state = 'plain'; }
  for (let i = 0; i < text.length; i++) {
    const c = text[i];
    if (state === 'quoted') {
      if (c === '"' && text[i + 1] === '"') { value += '"'; i++; }
      else if (c === '"') state = 'closed';
      else value += c;
    } else if (c === ',') cell();
    else if (c === '\r' || c === '\n') {
      if (c === '\r' && text[i + 1] === '\n') i++;
      cell(); if (row.some(Boolean)) rows.push(row); row = [];
    } else if (state === 'closed' || (c === '"' && value)) invalid('parse.csv', '', 'Unexpected text or quote in a CSV field.');
    else if (c === '"') state = 'quoted';
    else value += c;
  }
  if (state === 'quoted') invalid('parse.csv', '', 'Unclosed CSV quote.');
  cell(); if (row.some(Boolean)) rows.push(row);
  const keys = (rows.shift() ?? []).map(key => key.trim());
  if (!keys.length || keys.some(key => !key) || keys.length > 128 || !rows.length || rows.length > 500 ||
      new Set(keys).size !== keys.length || rows.some(r => r.length !== keys.length))
    invalid('parse.csv', '', 'CSV requires unique headers and up to 500 rows of equal width.');
  return { rows: rows.map(r => Object.fromEntries(keys.map((key, i) => [key, r[i]]))) };
}
function ymd(value: string) { return /^\d{8}$/.test(value) ? value.replace(/^(....)(..)(..)$/, '$1-$2-$3') : value; }
function amount(value: unknown, field: string) {
  if (typeof value !== 'number' && (typeof value !== 'string' || !/^-?\d+(?:\.\d+)?$/.test(value.trim())))
    invalid('mapping.number', field, 'Supply a decimal number.');
  const number = Number(value);
  if (!Number.isFinite(number)) invalid('mapping.number', field, 'Supply a finite number.');
  return number;
}
function x12(text: string, type: string): Row {
  const ids: Record<string, string> = { PurchaseOrder: '850', Shipment: '856', Invoice: '810', Acknowledgment: '997' };
  const separator = text[3], terminator = text[105];
  if (!text.startsWith('ISA') || !separator || !terminator || /[\w\s]/.test(separator + terminator) || separator === terminator || !text.endsWith(terminator))
    invalid('parse.x12', 'ISA', 'The browser demo requires a fixed-width ISA and distinct delimiters.');
  const segments = text.split(terminator).map(s => s.trim()).filter(Boolean).map(s => s.split(separator));
  const one = (name: string) => segments.find(s => s[0] === name) ?? [];
  const all = (name: string) => segments.filter(s => s[0] === name);
  const st = one('ST'), se = one('SE'), isa = one('ISA'), gs = one('GS'), ge = one('GE'), iea = one('IEA');
  const start = segments.indexOf(st), end = segments.indexOf(se);
  if (segments.length > 2000 || segments[0] !== isa || segments[1] !== gs || start !== 2 ||
      end !== segments.length - 3 || segments.at(-2) !== ge || segments.at(-1) !== iea ||
      ['ISA','GS','ST','SE','GE','IEA'].some(key => all(key).length !== 1) ||
      !st[2] || st[2] !== se[2] || !gs[6] || gs[6] !== ge[2] || !isa[13] || isa[13] !== iea[2] ||
      Number(se[1]) !== end - start + 1 || ge[1] !== '1' || iea[1] !== '1')
    invalid('parse.x12', 'Envelope', 'Expected one interchange, group and transaction with matching control numbers and counts.');
  if (st[1] !== ids[type]) invalid('parse.x12', 'ST', 'The X12 transaction does not match the selected document type.');
  const cur = one('CUR')[2];
  const products = (tag: string) => all(tag).map(s => ({
    productId: s[7], quantity: amount(s[2], 'quantity'), unitPrice: amount(s[4], 'unitPrice'),
  }));
  if (type === 'PurchaseOrder') return { orderId: one('BEG')[3], orderDate: ymd(one('BEG')[5] ?? ''), currency: cur, lines: products('PO1') };
  if (type === 'Invoice') return { invoiceId: one('BIG')[2], orderId: one('BIG')[4], invoiceDate: ymd(one('BIG')[1] ?? ''), currency: cur, total: amount(one('TDS')[1], 'total') / 100, lines: products('IT1') };
  if (type === 'Shipment') {
    let item: Row | undefined;
    const items: Row[] = [];
    for (const s of segments) {
      if (s[0] === 'LIN') { item = { productId: s[3] }; items.push(item); }
      if (s[0] === 'SN1' && item) item.quantity = amount(s[2], 'quantity');
    }
    return { shipmentId: one('BSN')[2], shipmentDate: ymd(one('BSN')[3] ?? ''), orderId: one('PRF')[1], carrier: one('TD5')[3], trackingNumber: one('REF')[2], items };
  }
  const disposition = one('AK9')[1];
  if (!['A','E','P','R','M','W','X'].includes(disposition)) invalid('parse.x12', 'AK9', 'Unknown acknowledgment disposition.');
  return { groupControl: one('AK1')[2], transactionControl: one('AK2')[2], accepted: disposition === 'A' || disposition === 'E' };
}
export function formatOf(content: string) {
  const text = content.trim();
  if (text.startsWith('ISA')) return 'X12';
  if (/^[{[]/.test(text)) return 'Json';
  return text.startsWith('<') ? 'Xml' : 'Csv';
}
export function parse(content: string, type: string) {
  checkSize(content);
  const text = content.trim();
  const format = formatOf(content);
  let data: unknown;
  try {
    if (format === 'X12') data = x12(text, type);
    else if (format === 'Json') data = JSON.parse(text);
    else if (format === 'Csv') data = csv(text);
    else {
      if (/<!\s*(?:DOCTYPE|ENTITY)/i.test(text)) invalid('parse.xml', '', 'XML declarations for DTDs and entities are disabled.');
      const doc = new DOMParser().parseFromString(text, 'application/xml');
      if (doc.querySelector('parsererror')) invalid('parse.xml', '', 'Malformed XML. Check tag names and nesting.');
      data = xml(doc.documentElement);
    }
  } catch (error) {
    if (error instanceof DocumentIssue) throw error;
    invalid('parse.invalid', '', 'Could not parse the selected document.');
  }
  if (!object(data)) invalid('parse.structure', '', 'The document must contain an object or tabular records.');
  guard(data);
  return { format, data };
}

const aliases: Record<string, string[]> = {
  orderId: ['purchaseReference', 'purchaseOrderNumber', 'poNumber'], orderDate: ['createdOn', 'orderCreated'],
  quantity: ['unitCount', 'qty'], unitPrice: ['priceEach', 'price'], productId: ['sku', 'productCode'],
};
function leaf(path: string) { return path.split('.').at(-1)!; }
function fields(row: Row, prefix = ''): string[] {
  return [...new Set(Object.entries(row).flatMap(([key, value]) => {
    const path = prefix + key;
    if (Array.isArray(value)) return value.filter(object).flatMap(item => fields(item, path + '[].'));
    return object(value) ? fields(value, path + '.') : [path];
  }))];
}
export function suggest(content: string, type: string) {
  const { format, data } = parse(content, type);
  const paths = fields(data).slice(0, 500);
  const needed = required[type] ?? [];
  const targets = [...needed, ...(optional[type] ?? [])];
  const ambiguous: string[] = [];
  const suggestions = targets.flatMap(target => {
    const field = leaf(target);
    const match = paths.filter(path => path === target ||
      [field, ...(aliases[field] ?? [])].some(name => name.toLowerCase() === leaf(path).toLowerCase()) &&
      (!target.includes('[]') || path.includes('[]')));
    const exact = match.find(path => path === target);
    if (!exact && match.length > 1) ambiguous.push(target);
    const source = exact ?? (match.length === 1 ? match[0] : undefined);
    if (!source) return [];
    const operation = /quantity|price|amount|total|tax/i.test(field) ? 'decimal' : /date$/i.test(field) ? 'date' : field === 'currency' ? 'upper' : 'copy';
    return [{ source, target, operation, confidence: null, explanation: exact ? 'Exact canonical field.' : 'Recognized field name.' }];
  });
  return { format, fields: paths, targets, required: needed, suggestion: {
    provider: 'Rule-based', suggestions, ambiguous, warnings: format === 'X12' ? ['Supported X12 fields use built-in translation.'] : [],
    missing: needed.filter(target => !suggestions.some(rule => rule.target === target)),
  } };
}
function read(root: unknown, path: string): unknown {
  return path.split('.').reduce<unknown>((node, key) => object(node) && Object.hasOwn(node, key) ? node[key] : undefined, root);
}
function convert(value: unknown, rule: Rule) {
  const field = rule.target;
  const input = value === undefined || value === null || value === '' ? rule.default : value;
  if (input === undefined) {
    if (rule.required) invalid('mapping.required', field, 'A required source field is missing.');
    return undefined;
  }
  switch (rule.operation) {
    case 'copy': return input;
    case 'trim': return String(input).trim();
    case 'upper': return String(input).toUpperCase();
    case 'decimal': return amount(input, field);
    case 'multiply': return amount(amount(input, field) * amount(rule.argument, field), field);
    case 'date': {
      const date = ymd(String(input));
      const parsed = new Date(date);
      if (!/^\d{4}-\d{2}-\d{2}$/.test(date) || Number.isNaN(+parsed) || parsed.toISOString().slice(0, 10) !== date)
        invalid('mapping.date', field, 'Use yyyy-MM-dd or yyyyMMdd.');
      return date;
    }
    case 'enum': {
      const option = rule.argument?.split(',').map(pair => pair.split('=')).find(([key]) => key === String(input));
      if (!option?.[1]) invalid('mapping.enum', field, 'Supply a matching key=value enum entry.');
      return option[1];
    }
    default: invalid('mapping.operation', field, 'Unsupported mapping operation.');
  }
}
function validate(data: Row, type: string) {
  if (!required[type]) invalid('document.type', '', 'Unsupported document type.');
  for (const target of required[type]) {
    const [array, item] = target.split('[].');
    const rows = data[array];
    const values = item ? Array.isArray(rows) ? rows.map(row => read(row, item)) : [] : [read(data, target)];
    for (const value of values.length ? values : [undefined]) {
      if (value === undefined || value === null || (typeof value === 'string' && !value.trim()))
        invalid('canonical.required', target, 'A canonical field is missing.');
      const name = leaf(target);
      if (/quantity|unitPrice|total/i.test(name) && (typeof value !== 'number' || !Number.isFinite(value) || value < 0 || (name === 'quantity' && value === 0)))
        invalid('canonical.number', target, 'Supply a valid non-negative measure and positive quantity.');
      if (/date$/i.test(name)) convert(value, { source: null, target, operation: 'date' });
      if (name === 'accepted' && typeof value !== 'boolean') invalid('canonical.boolean', target, 'Use a JSON boolean.');
      if (/Id$|Control$/.test(name) && typeof value !== 'string') invalid('canonical.text', target, 'Use a text identifier.');
    }
  }
  return data;
}
export function transform(content: string, type: string, rules: Rule[]) {
  const { data, format } = parse(content, type);
  if (format === 'X12') return validate(data, type);
  const result: Row = {};
  const allowed = [...(required[type] ?? []), ...(optional[type] ?? [])];
  const touched = new Set<string>();
  const arraySources = new Map<string, string>();
  for (const rule of rules) {
    if (!allowed.includes(rule.target) || touched.has(rule.target)) invalid('mapping.target', rule.target, 'Choose a unique canonical target.');
    touched.add(rule.target);
    const [target, property] = rule.target.split('[].');
    const [source, subpath] = (rule.source ?? '').split('[].');
    if (property) {
      if (!subpath || (arraySources.has(target) && arraySources.get(target) !== source))
        invalid('mapping.collection', rule.target, 'Collection rules must use the same source array.');
      arraySources.set(target, source);
      const values = read(data, source);
      if (!Array.isArray(values)) invalid('mapping.collection', rule.target, 'Choose a source collection.');
      const rows = (result[target] ??= values.map(() => ({}))) as Row[];
      values.forEach((row, i) => { rows[i][property] = convert(read(row, subpath), rule); });
    } else {
      const rows = read(data, source);
      const value = subpath && Array.isArray(rows) ? read(rows[0], subpath) : rows;
      result[target] = convert(value, rule);
    }
  }
  return validate(result, type);
}
