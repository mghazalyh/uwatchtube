import React, { useEffect, useState } from 'react';

interface IosStatus {
  available: boolean;
  message?: string;
  bundleId?: string;
  displayName?: string;
  version?: string;
  build?: string;
  sizeBytes?: number;
  updatedUtc?: string;
  fileName?: string;
  downloadUrl?: string;
  manifestUrl?: string;
  installUrl?: string;
}

function fmtBytes(n?: number): string {
  if (n == null) return '';
  if (n < 1024 * 1024) return `${(n / 1024).toFixed(0)} KB`;
  return `${(n / 1024 / 1024).toFixed(1)} MB`;
}

/**
 * One-tap iOS install (Ad Hoc OTA). Requires HTTPS: open this page through
 * the public tunnel URL — itms-services refuses plain-HTTP manifests.
 */
export function InstallPage() {
  const [status, setStatus] = useState<IosStatus | null>(null);
  const [error, setError] = useState('');
  const [copied, setCopied] = useState(false);
  const [checkedAt, setCheckedAt] = useState<Date | null>(null);

  const load = async () => {
    try {
      const r = await fetch('/api/v1/ios/status');
      if (!r.ok) throw new Error(`HTTP ${r.status}`);
      setStatus(await r.json());
      setError('');
      setCheckedAt(new Date());
    } catch (e: any) {
      setError(String(e?.message ?? e));
    }
  };

  useEffect(() => {
    load();
    // Live metadata: a fresh IPA dropped on the server shows up here without
    // a page refresh. Downloads always hit the current file anyway (same URL,
    // no-cache), this just keeps the displayed version honest.
    const t = setInterval(load, 15000);
    return () => clearInterval(t);
  }, []);

  return (
    <div>
      <h1>iOS App</h1>
      {error && (
        <p role="alert">
          Failed to load install status: {error}{' '}
          <button type="button" onClick={() => window.location.reload()}>Retry</button>
        </p>
      )}
      {!status && !error && <p>Loading…</p>}
      {status && !status.available && (
        <p role="alert">No signed IPA on the server yet ({status.message ?? 'missing'}). Copy the latest <code>*-signed.ipa</code> to the server&apos;s <code>dist-ios/</code> folder on deploy.</p>
      )}
      {status?.available && (
        <>
          <p>
            <strong>{status.displayName}</strong> v{status.version} (build {status.build}) ·{' '}
            {fmtBytes(status.sizeBytes)} · updated {status.updatedUtc ? new Date(status.updatedUtc).toLocaleString() : ''}
          </p>
          <p style={{ fontSize: 12, color: '#aaa' }}>
            Status checked {checkedAt ? checkedAt.toLocaleTimeString() : '…'} (auto-refreshes every 15s).{' '}
            <button type="button" onClick={load}>Check now</button>
          </p>
          <p>
            <a href={status.installUrl} style={{ display: 'inline-block', padding: '12px 24px', background: '#ff0033', color: '#fff', borderRadius: 10, fontWeight: 700, textDecoration: 'none' }}>
              Install on this iPhone
            </a>
          </p>
          <p style={{ fontSize: 13, color: '#aaa' }}>
            Open this page in Safari on your iPhone via the HTTPS tunnel URL (not LAN HTTP — Apple
            rejects non-HTTPS manifests). After install: Settings → General → VPN &amp; Device
            Management → trust the profile, then open the app.
          </p>
          <p style={{ fontSize: 13 }}>
            <a href={status.downloadUrl}>Download .ipa directly</a>
            {' · '}
            <button
              type="button"
              onClick={() => {
                if (status.manifestUrl) {
                  navigator.clipboard?.writeText(status.manifestUrl)
                    .then(() => setCopied(true))
                    .catch(() => setCopied(false));
                }
              }}
            >
              {copied ? 'Copied ✓' : 'Copy manifest URL'}
            </button>
          </p>
        </>
      )}
    </div>
  );
}
