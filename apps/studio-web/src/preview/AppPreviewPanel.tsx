import type { ReactNode } from 'react'
import { IPhoneFrame } from '../ui/IPhoneFrame'
import { StatusLabel } from '../ui/StatusLabel'

import type { PreviewSyncState } from './syncState'

type AppPreviewPanelProps = {
  previewState: PreviewSyncState
  /** PC幅でパネルを隠す操作。狭幅（SidePanel 内）では渡さない。 */
  onHide?: () => void
  /** 端末枠の上に置く操作（表示する画面の切り替えなど）。 */
  controls?: ReactNode
  /** 端末の画面の中身。 */
  children: ReactNode
}

/**
 * 「アプリでの見え方」の右パネル（Figma v2 E02 `65:610` の右側）。各編集画面で共通に使う。
 * 中身は画面ごとに children で渡す。編集中の内容を近似表示するもので、実機・SwiftUI の表示を代替しない（12 §5、07 EV-20）。
 */
export function AppPreviewPanel({ previewState, onHide, controls, children }: AppPreviewPanelProps) {
  return (
    <aside
      aria-label="アプリでの見え方"
      className="flex w-[350px] shrink-0 flex-col gap-3 overflow-y-auto border-l border-border-subtle bg-surface-subtle p-5"
    >
      <div className="flex items-center justify-between gap-2">
        <h2 className="text-[13px] leading-[18px] font-bold text-text-primary">アプリでの見え方</h2>
        {onHide && (
          <button
            type="button"
            onClick={onHide}
            className="rounded-sm text-[12px] leading-[17px] text-text-muted hover:text-text-primary focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-brand"
          >
            隠す
          </button>
        )}
      </div>

      {previewState === 'published' ? (
        <StatusLabel tone="success">公開中と同じ内容を表示</StatusLabel>
      ) : previewState === 'publishedWithChanges' ? (
        <StatusLabel tone="warning">編集中（未公開）を表示</StatusLabel>
      ) : (
        <p className="text-[12px] leading-[17px] text-text-muted">未公開の下書きを表示</p>
      )}

      {controls}

      <IPhoneFrame className="max-w-[292px] self-center">{children}</IPhoneFrame>

      <p className="text-[11px] leading-4 text-text-muted">実際の見え方と一部異なる場合があります。</p>
    </aside>
  )
}
