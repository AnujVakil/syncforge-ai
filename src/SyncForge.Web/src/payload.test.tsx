import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { afterEach, describe, expect, it } from 'vitest';
import { csvRows, ediSegments, PayloadViewer } from './payload';

afterEach(cleanup);

describe('document viewers', () => {
  it('derives custom ISA separators and preserves empty elements', () => {
    const isa = 'ISA*00*          *00*          *ZZ*DEMORETAIL     *ZZ*DEMOSUPPLY     *261130*1200*U*00401*000000002*0*T*:~';
    const edi = (isa + 'ST*856*0001~HL*1**S~').replaceAll('*', '|').replaceAll('~', '!');
    expect(ediSegments(edi)?.[2]).toEqual(['HL', '1', '', 'S']);
    render(<PayloadViewer source={edi} formatted={edi} format="X12" />);
    expect(screen.getByRole('region', { name: 'EDI segments' })).toBeTruthy();
    expect(screen.getByText('Hierarchical level')).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: 'Raw text' }));
    expect(screen.queryByRole('region', { name: 'EDI segments' })).toBeNull();
  });

  it('renders CSV quoting and multiline values without interpreting the content', () => {
    const data = 'id,note\r\n1,"A, B"\r\n2,"first\nsecond ""quoted"""';
    expect(csvRows(data)).toEqual([['id', 'note'], ['1', 'A, B'], ['2', 'first\nsecond "quoted"']]);
    render(<PayloadViewer source={data} formatted={data} format="Csv" />);
    expect(screen.getByRole('columnheader', { name: 'note' })).toBeTruthy();
    expect(screen.getByText('A, B')).toBeTruthy();
  });
});
