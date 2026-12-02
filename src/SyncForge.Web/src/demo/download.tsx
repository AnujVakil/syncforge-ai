import type { ReactNode } from 'react';
import { api, browserDemo } from '../api';

export function DownloadLink({ path, filename, className, children }: { path: string; filename: string; className?: string; children: ReactNode }) {
  if (!browserDemo) return <a className={className} href={'/api' + path}>{children}</a>;
  return <button type="button" className={className} onClick={async () => {
    const text = await api<string>(path);
    const url = URL.createObjectURL(new Blob([text], { type: 'text/plain;charset=utf-8' }));
    const link = document.createElement('a');
    link.href = url;
    link.download = filename;
    link.click();
    setTimeout(() => URL.revokeObjectURL(url), 1000);
  }}>{children}</button>;
}
