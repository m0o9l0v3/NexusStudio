import type { ReactNode } from 'react'

// 2026-11-16 の実測寸法を使用。公式ベゼル画像はライセンスのため含めない。
const u = (value: number) => `${value / 1350 * 100}cqw`
const pt = (value: number) => `${value / 402 * 100}cqw`

export function IPhoneFrame({ children, className = '' }: { children: ReactNode; className?: string }) {
  return (
    <div className={`relative w-full shrink-0 ${className}`} style={{ aspectRatio: '1350 / 2760', containerType: 'inline-size' }} data-device-frame="drawn">
      {[{ left: 14, top: 450, height: 100 }, { left: 14, top: 610, height: 190 }, { left: 14, top: 830, height: 190 }, { left: 1314, top: 650, height: 280 }].map((button) => (
        <div key={button.top} aria-hidden className="pointer-events-none absolute" style={{ left: u(button.left), top: u(button.top), width: u(22), height: u(button.height), borderRadius: u(12), background: 'linear-gradient(90deg, var(--device-frame-lo), var(--device-frame-hi), var(--device-frame-mid))' }} />
      ))}
      <div aria-hidden className="pointer-events-none absolute" style={{ inset: `${u(26)} ${u(28)}`, borderRadius: u(224), background: 'linear-gradient(110deg, var(--device-frame-lo), var(--device-frame-hi) 15%, var(--device-frame-mid) 30%, var(--device-frame-lo) 55%, var(--device-frame-hi) 85%, var(--device-frame-lo))', boxShadow: '0 8px 18px #0004, 0 2px 5px #0006, inset 0 1px 2px #ffffff88, inset 0 -2px 3px #000a' }} />
      <div aria-hidden className="pointer-events-none absolute" style={{ inset: `${u(36)} ${u(38)}`, borderRadius: u(214), background: 'var(--device-bezel)', boxShadow: 'inset 0 1px 2px #ffffff33' }} />
      <div className="absolute flex flex-col overflow-hidden bg-surface" style={{ left: u(72), top: u(69), width: u(1206), height: u(2622), borderRadius: u(180), containerType: 'inline-size' }}>
        <div aria-hidden className="pointer-events-none relative shrink-0 text-text-primary" style={{ height: pt(62) }}>
          <span className="absolute font-bold tabular-nums" style={{ left: pt(31), top: pt(19), fontSize: pt(17) }}>9:41</span>
          <div className="absolute left-1/2 -translate-x-1/2 rounded-full bg-black" style={{ top: pt(14), width: pt(125), height: pt(36) }}><div className="absolute rounded-full" style={{ right: pt(11), top: pt(12), width: pt(12), height: pt(12), background: 'radial-gradient(circle at 35% 35%, var(--device-lens), #030406 70%)' }} /></div>
          <svg className="absolute" style={{ right: pt(26), top: pt(23), width: pt(74), height: pt(16) }} viewBox="0 0 74 16" fill="currentColor"><path d="M0 12h3v3H0zm5-3h3v6H5zm5-3h3v9h-3zm5-4h3v13h-3zM23 5c5-4 11-4 16 0l-2 2c-4-3-8-3-12 0zm3 4c3-2 7-2 10 0l-2 2c-2-1-4-1-6 0zm4 4h2v2h-2z"/><rect x="44" y="3" width="25" height="12" rx="3" fill="none" stroke="currentColor"/><rect x="46" y="5" width="20" height="8" rx="1"/><path d="M70 7h2v4h-2z"/></svg>
        </div>
        <div tabIndex={0} className="flex min-h-0 flex-1 flex-col gap-3 overflow-y-auto px-4 focus-visible:outline-2 focus-visible:-outline-offset-2 focus-visible:outline-brand" style={{ scrollbarWidth: 'thin' }}>{children}</div>
        <div aria-hidden className="pointer-events-none relative shrink-0" style={{ height: pt(34) }}><div className="absolute left-1/2 -translate-x-1/2 rounded-full bg-text-primary" style={{ bottom: pt(8), width: pt(134), height: pt(5) }} /></div>
      </div>
    </div>
  )
}
