/** プレビューに表示している内容と公開状態の関係。 */
export type PreviewSyncState = 'published' | 'publishedWithChanges' | 'unpublished'

/**
 * 公開状態（`PublicationSummary.state`）と未保存の有無から、プレビューの表示内容を決める。
 * 公開中で変更が無いときだけ「公開中と同じ内容」とする。
 */
export function previewSyncState(publicationState: string | null | undefined, live: boolean, dirty: boolean): PreviewSyncState {
  if (publicationState === 'published' && !dirty) return 'published'
  return live ? 'publishedWithChanges' : 'unpublished'
}
