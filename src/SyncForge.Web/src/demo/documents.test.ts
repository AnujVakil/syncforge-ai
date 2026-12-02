import { describe, expect, it } from 'vitest';
import { parse, suggest, transform } from './documents';
import { samples } from './samples';

const sample = (id: string) => samples.find(item => item.id === id)!;
describe('local document processing', () => {
  it.each(['json', 'unfamiliar', 'xml', 'csv'])('maps a real repository fixture %s', id => {
    const { content, type } = sample(id);
    const inspected = suggest(content, type);
    expect(inspected.suggestion.provider).toBe('Rule-based');
    expect(inspected.suggestion.missing).toEqual([]);
    const result = transform(content, type, inspected.suggestion.suggestions);
    if (type === 'Shipment') expect(result.items).toEqual(expect.arrayContaining([{ productId: 'PAPER-A4', quantity: 12 }]));
    else expect(result.lines).toEqual(expect.arrayContaining([expect.objectContaining({ quantity: id === 'unfamiliar' ? 7 : 12 })]));
  });
  it.each([
    ['850', 'orderId', 'PO-RETAIL-100'], ['856', 'shipmentId', 'SHIP-RETAIL-100'],
    ['810', 'total', 51], ['997', 'accepted', true],
  ])('checks and translates X12 %s', (id, field, expected) => {
    const value = sample(id);
    expect(transform(value.content, value.type, [])).toHaveProperty(field, expected);
    expect(() => parse(value.content.replace(/SE\*\d+/, 'SE*99'), value.type)).toThrow('matching control numbers and counts');
  });
  it('rejects malformed, oversized, unsafe and unsupported structures', () => {
    expect(() => parse(sample('bad-xml').content, 'Shipment')).toThrow('Malformed XML');
    expect(() => parse('<!DOCTYPE data [<!ENTITY secret SYSTEM "https://example.invalid/a">]><data>&secret;</data>', 'Invoice')).toThrow('entities are disabled');
    expect(() => parse('{"__proto__":{"value":true}}', 'Invoice')).toThrow('unsupported field');
    expect(() => parse('a,a\n1,2', 'Invoice')).toThrow('unique headers');
    expect(() => parse('a\n' + 'x'.repeat(131073), 'Invoice')).toThrow('128 KiB');
  });
  it('handles quoted CSV and rejects invalid calendar dates', () => {
    expect(parse('item,note\n"a,b","two"" quotes"', 'Invoice').data.rows).toEqual([{ item: 'a,b', note: 'two" quotes' }]);
    const { content, type } = sample('json');
    const rules = suggest(content, type).suggestion.suggestions;
    expect(() => transform(content.replace('2026-11-30', '2026-02-30'), type, rules)).toThrow('yyyy-MM-dd');
  });
});
