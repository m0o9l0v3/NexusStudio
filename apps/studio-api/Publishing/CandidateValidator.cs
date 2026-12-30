using StudioApi.Events;
using StudioApi.Models;
using StudioApi.Reference;
using StudioApi.Services.MapValidation;
using MapFinding = StudioApi.Services.MapValidation.ValidationFinding;

namespace StudioApi.Publishing;

/// <summary>検証の所見1件（11 VA-05：対象・理由・修正先）。</summary>
/// <param name="Severity">blocking（公開阻止）／warning（要確認）／info（情報）。</param>
/// <param name="TargetKind">所見が指す対象の種類（修正先）。</param>
/// <param name="Path">対象の中の位置（例：slots[1].venues[0]）。対象全体ならnull。</param>
public sealed record ValidationFinding(
    string Severity,
    string Code,
    string Message,
    string TargetKind,
    string TargetId,
    string TargetLabel,
    string? Path);

public static class FindingSeverity
{
    public const string Blocking = "blocking";
    public const string Warning = "warning";
    public const string Info = "info";
}

/// <summary>
/// 公開候補の検証（07 §6 E01〜E10・W01・W03、08、11 §6）。
/// 選んでいない下書きの問題は見ない（RA-01）。検証処理が例外で終わった場合は呼び出し側が「検証失敗」として扱い、合格にしない（RA-07）。
/// テストで検証処理の失敗を再現できるよう、中身は仮想メソッドにしている。
/// </summary>
public class CandidateValidator(TimeProvider timeProvider, MapDatasetValidator mapValidator, ApprovedMapSettingsSource mapSettings)
{
    /// <summary>地図の検証結果のうち、所見に載せる件数の上限（残りは件数だけ示す）。</summary>
    private const int MapErrorLimit = 20;

    private static readonly TimeZoneInfo Campus = TimeZoneInfo.FindSystemTimeZoneById("Asia/Tokyo");

    public virtual IReadOnlyList<ValidationFinding> Validate(PublishCandidate candidate)
    {
        var findings = new List<ValidationFinding>();
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(timeProvider.GetUtcNow(), Campus).DateTime);
        var seen = new HashSet<(string, string)>();

        foreach (var item in candidate.Items)
        {
            var entry = item.Entry;
            var add = Adder(findings, entry.TargetKind, entry.TargetId, item.Label);

            if (!seen.Add((entry.TargetKind, entry.TargetId)))
            {
                add(FindingSeverity.Blocking, "duplicate_target", "同じ対象が2回含まれています。", null);
                continue;
            }

            if (!PublishTargetKind.All.Contains(entry.TargetKind) || entry.Action is not (ReleaseAction.Publish or ReleaseAction.Withdraw or ReleaseAction.Restore))
            {
                add(FindingSeverity.Blocking, "invalid_entry", "公開できない対象か操作です。", null);
                continue;
            }

            if (!item.Exists)
            {
                add(FindingSeverity.Blocking, "target_not_found", "対象が見つかりません。", null);
                continue;
            }

            var state = PublicationState.Of(item.Publication, item.CurrentRevisionId);
            if (entry.Action == ReleaseAction.Withdraw)
            {
                ValidateWithdraw(candidate, item, state, add);
                continue;
            }

            if (entry.Action == ReleaseAction.Restore)
            {
                if (!ValidateRestore(candidate, item, add))
                {
                    continue;
                }
            }
            else if (entry.RevisionId is null || entry.RevisionId != item.CurrentRevisionId || item.CandidatePayload is null)
            {
                // 確認した版と現在の下書きが違う（別の画面で保存された）。古い確認結果で公開しない（07 E06）。
                add(FindingSeverity.Blocking, "stale_revision", "確認した後に下書きが保存されました。最新の保存内容で確認し直してください。", null);
                continue;
            }
            else if (state == PublicationState.Published)
            {
                add(FindingSeverity.Blocking, "no_changes", "公開中の内容と同じです。公開する変更がありません。", null);
                continue;
            }

            switch (item.CandidatePayload)
            {
                case EventDraft draft:
                    ValidateEvent(candidate, Guid.Parse(entry.TargetId), draft, today, add);
                    if (entry.Action == ReleaseAction.Restore && item.Original is not null)
                    {
                        CompareAllDayTimes(candidate, item.Original, draft, add);
                    }

                    break;
                case OccurrenceDraft draft:
                    ValidateOccurrence(candidate, Guid.Parse(entry.TargetId), draft, add, findings);
                    break;
                case List<CategoryDraft> items:
                    ValidateCategories(candidate, items, add);
                    break;
                case SpotDraft draft:
                    ValidateSpot(candidate, entry.TargetId, draft, add);
                    break;
                case MapDataset dataset:
                    ValidateMap(candidate, dataset, add);
                    break;
            }
        }

        ValidateBundle(candidate, findings);
        return findings;
    }

    /// <summary>
    /// 参加者向け bundle の大きさ（E2-5 §3.4）と不変条件（§5.3）。ほかに公開阻止が無いとき、公開後の内容で bundle を組み立てて確かめる。
    /// 所見は bundle に入る最初の対象に付ける（E2-5 改訂1 でイベント・開催回・カテゴリ一覧も bundle に入る）。
    /// 版番号と Release ID はまだ決まっていないため、桁の最も多い値で代用する（実際より小さく測らない）。
    /// </summary>
    private void ValidateBundle(PublishCandidate candidate, List<ValidationFinding> findings)
    {
        var item = ParticipantBundleProjection.Affects(candidate) ? candidate.Items[0] : null;
        // ほかの理由で公開できない候補は bundle を作らないため測らない（予約表と衝突する ID などは組み立てられない）。
        if (item is null || findings.Any(f => f.Severity == FindingSeverity.Blocking))
        {
            return;
        }

        var bundle = ParticipantBundleProjection.Build(candidate.After, candidate.Reservations, long.MaxValue, Guid.Empty, timeProvider.GetUtcNow());
        var length = bundle.Length;
        var add = Adder(findings, item.Entry.TargetKind, item.Entry.TargetId, item.Label);
        var violations = ParticipantBundleInvariants.Check(bundle, candidate.After);
        if (violations.Count > 0)
        {
            // 個々の検証を通っても、組み合わせた結果が配信契約を破る場合（射影の不具合を含む）は公開しない。
            add(FindingSeverity.Blocking, "bundle_invariant_violated", $"参加者向けの配信データが配信契約（E2-5 §5.3・改訂1 §2.1）を満たしません：{string.Join(" ", violations.Take(5))}", null);
        }

        if (length > ParticipantBundleProjection.HardLimitBytes)
        {
            add(FindingSeverity.Blocking, "bundle_too_large", $"参加者向けの配信データが上限（10 MiB）を超えます（{Megabytes(length)}）。地図や Spot の内容を見直してください。", null);
        }
        else if (length > ParticipantBundleProjection.WarningBytes)
        {
            add(FindingSeverity.Warning, "bundle_large", $"参加者向けの配信データが {Megabytes(length)} になります（目安 2 MiB）。重複や頂点の多すぎる図形がないか確認してください。", null);
        }

        if (candidate.CurrentBundleLength is { } previous && length >= previous * ParticipantBundleProjection.GrowthWarningRatio)
        {
            add(FindingSeverity.Warning, "bundle_grew", $"参加者向けの配信データが、いま配信している版（{Megabytes(previous)}）の1.5倍以上（{Megabytes(length)}）になります。意図した増加か確認してください。", null);
        }
    }

    private static string Megabytes(long bytes) => $"{bytes / 1024d / 1024d:0.00} MiB";

    /// <summary>
    /// 過去の版からの復旧（11 §6・§7）。戻す版が過去に公開されていたこと、現在の公開と違うことを確かめる。
    /// 内容の検証は通常の公開と同じく、現在の関連データと組み合わせて行う。
    /// </summary>
    /// <returns>内容の検証へ進めるか。</returns>
    private static bool ValidateRestore(PublishCandidate candidate, CandidateItem item, Add add)
    {
        if (item.CandidatePayload is null)
        {
            add(FindingSeverity.Blocking, "restore_revision_not_found", "戻す版が見つかりません。", null);
            return false;
        }

        if (!item.WasPublished)
        {
            add(FindingSeverity.Blocking, "restore_revision_not_published", "戻せるのは過去に公開した版だけです。", null);
            return false;
        }

        if (PublicationState.IsLive(PublicationState.Of(item.Publication, item.CurrentRevisionId))
            && SamePayload(PublishedPayload(candidate.Before, item.Entry), item.CandidatePayload))
        {
            add(FindingSeverity.Blocking, "no_changes", "公開中の内容と同じです。戻す変更がありません。", null);
            return false;
        }

        // 地図は下書きを編集しないため、退避するものが無い（取り込んだ版はそのまま残る）。
        if (item.Entry.TargetKind != PublishTargetKind.Map && item.CurrentRevisionId != item.Publication?.RevisionId)
        {
            add(FindingSeverity.Info, "restore_stashes_draft", "未公開の下書きがあります。復旧の前に退避し、Releases の履歴から内容を確認できます。", null);
        }

        switch (item.CandidatePayload)
        {
            case List<CategoryDraft> items:
                var missing = candidate.CurrentCategoryIds.Count(id => items.All(c => c.Id != id));
                if (missing > 0)
                {
                    add(FindingSeverity.Blocking, "restore_category_missing", $"戻す版には、現在のカテゴリのうち{missing}件がありません。カテゴリは削除できないため、この版には戻せません。", "items");
                }

                break;
            case OccurrenceDraft draft when candidate.CurrentOccurrenceDays.TryGetValue(Guid.Parse(item.Entry.TargetId), out var days):
                foreach (var (dayId, date) in days.Where(d => candidate.DraftDayReferences.Contains(d.Key)))
                {
                    var restored = draft.Days.FirstOrDefault(d => d.Id == dayId);
                    if (restored is null)
                    {
                        add(FindingSeverity.Blocking, "restore_day_in_use", $"{date:M月d日}はイベントの下書きが参照しているため、この開催日が無い版には戻せません。", "days");
                    }
                    else if (restored.Date != date)
                    {
                        add(FindingSeverity.Blocking, "restore_day_in_use", $"{date:M月d日}はイベントの下書きが参照しているため、日付が違う版（{restored.Date:M月d日}）には戻せません。", "days");
                    }
                }

                break;
        }

        return true;
    }

    /// <summary>終日枠の時刻が、戻す版を公開していた当時と現在の開催時間で違えば示す（11 §7、RA-10）。</summary>
    private static void CompareAllDayTimes(PublishCandidate candidate, PublishedSet original, EventDraft draft, Add add)
    {
        for (var i = 0; i < draft.Slots.Count; i++)
        {
            var slot = draft.Slots[i];
            if (slot.TimeMode != "allDay" || slot.OcDayId is not { } dayId)
            {
                continue;
            }

            var then = original.FindDay(dayId)?.Day;
            var now = candidate.After.FindDay(dayId)?.Day;
            if (then is null || now is null || (then.PublicStart == now.PublicStart && then.PublicEnd == now.PublicEnd))
            {
                continue;
            }

            add(FindingSeverity.Warning, "restore_all_day_time_differs",
                $"{now.Date:M月d日}の終日枠は、当時 {Hours(then)} でしたが、現在の開催時間 {Hours(now)} で公開されます。", $"slots[{i}]");
        }
    }

    private static object? PublishedPayload(PublishedSet set, PublishEntry entry) => entry.TargetKind switch
    {
        PublishTargetKind.Event => Guid.TryParse(entry.TargetId, out var id) && set.Events.TryGetValue(id, out var e) ? e.Draft : null,
        PublishTargetKind.Occurrence => Guid.TryParse(entry.TargetId, out var id) && set.Occurrences.TryGetValue(id, out var o) ? o.Draft : null,
        PublishTargetKind.Categories => set.Categories?.Items,
        PublishTargetKind.Spot => set.Spots.TryGetValue(entry.TargetId, out var s) ? s.Draft : null,
        PublishTargetKind.Map => set.Map?.Dataset,
        _ => null,
    };

    private static bool SamePayload(object? a, object? b)
        => a is not null && b is not null
           && System.Text.Json.JsonSerializer.Serialize(a, a.GetType(), EventDraftRules.JsonOptions) == System.Text.Json.JsonSerializer.Serialize(b, b.GetType(), EventDraftRules.JsonOptions);

    private delegate void Add(string severity, string code, string message, string? path);

    private static Add Adder(List<ValidationFinding> findings, string kind, string id, string label)
        => (severity, code, message, path) => findings.Add(new ValidationFinding(severity, code, message, kind, id, label, path));

    private static void ValidateWithdraw(PublishCandidate candidate, CandidateItem item, string state, Add add)
    {
        var entry = item.Entry;
        if (!PublicationState.IsLive(state))
        {
            add(FindingSeverity.Blocking, "not_published", "公開中ではないため取り下げられません。", null);
            return;
        }

        // 取り下げでは下書きの入力不足を阻止理由にしない（07 EV-25、11 §6）。公開中のイベントが使っている参照先だけは止める。
        switch (entry.TargetKind)
        {
            case PublishTargetKind.Categories:
                add(FindingSeverity.Blocking, "withdraw_not_supported", "カテゴリ一覧は取り下げられません。使わないカテゴリは「新規選択停止」にしてください。", null);
                break;
            case PublishTargetKind.Occurrence:
                var occurrenceId = Guid.Parse(entry.TargetId);
                var usingOccurrence = candidate.After.Events.Values.Where(e => e.Draft.OccurrenceId == occurrenceId).Select(e => PublishCandidate.EventLabel(e.Draft.Title)).ToList();
                if (usingOccurrence.Count > 0)
                {
                    add(FindingSeverity.Blocking, "occurrence_in_use", $"公開中のイベント（{Summarize(usingOccurrence)}）がこの開催回を使っています。先にイベントを取り下げるか、別の開催回へ変更して公開してください。", null);
                }

                break;
            case PublishTargetKind.Spot:
                var usingSpot = candidate.After.Events.Values
                    .Where(e => e.Draft.Slots.Any(s => s.Venues.Any(v => string.Equals(v.CanonicalSpotId, entry.TargetId, StringComparison.Ordinal))))
                    .Select(e => PublishCandidate.EventLabel(e.Draft.Title)).ToList();
                if (usingSpot.Count > 0)
                {
                    add(FindingSeverity.Blocking, "spot_in_use", $"公開中のイベント（{Summarize(usingSpot)}）がこのSpotを会場にしています。先にイベントの会場を変更して公開してください。", null);
                }

                break;
            case PublishTargetKind.Map:
                // 公開中の Spot は地図の目的地Featureから位置を得る。地図だけを取り下げると Spot の位置が無くなる（決定事項31 D2）。
                var mappedSpots = candidate.After.Spots.Select(s => PublishCandidate.SpotLabel(s.Value.Draft.Name, s.Key)).ToList();
                if (mappedSpots.Count > 0)
                {
                    add(FindingSeverity.Blocking, "map_in_use", $"公開中のSpot（{Summarize(mappedSpots)}）が地図の場所を使っています。先にSpotを取り下げてください。", null);
                }

                break;
        }
    }

    private static void ValidateEvent(PublishCandidate candidate, Guid eventId, EventDraft draft, DateOnly today, Add add)
    {
        var published = candidate.Before.Events.TryGetValue(eventId, out var before) ? before.Draft : null;

        // E01：共通情報
        if (string.IsNullOrWhiteSpace(draft.Title))
        {
            add(FindingSeverity.Blocking, "title_required", "タイトルを入力してください。", "title");
        }

        if (string.IsNullOrWhiteSpace(draft.Description))
        {
            add(FindingSeverity.Blocking, "description_required", "説明を入力してください。", "description");
        }

        // E10：カテゴリ
        if (draft.CategoryId is not { } categoryId)
        {
            add(FindingSeverity.Blocking, "category_required", "カテゴリを選んでください。", "categoryId");
        }
        else if (candidate.After.Categories?.Items.FirstOrDefault(c => c.Id == categoryId) is not { } category)
        {
            add(FindingSeverity.Blocking, "category_unpublished", "カテゴリが公開されていません。先にカテゴリ一覧を公開してください。", "categoryId");
        }
        else if (!category.Selectable && published?.CategoryId != categoryId)
        {
            add(FindingSeverity.Blocking, "category_not_selectable", $"カテゴリ「{category.Name}」は新規選択停止のため、新たに割り当てられません。", "categoryId");
        }

        // E09：開催回
        OccurrenceDraft? occurrence = null;
        if (draft.OccurrenceId is not { } occurrenceId)
        {
            add(FindingSeverity.Blocking, "occurrence_required", "開催回を選んでください。", "occurrenceId");
        }
        else if (!candidate.After.Occurrences.TryGetValue(occurrenceId, out var publishedOccurrence))
        {
            add(FindingSeverity.Blocking, "occurrence_unpublished", "開催回が公開されていません。先に開催回を公開してください。", "occurrenceId");
        }
        else
        {
            occurrence = publishedOccurrence.Draft;
        }

        // E02：開催枠
        if (draft.Slots.Count == 0)
        {
            add(FindingSeverity.Blocking, "slots_required", "開催枠を1つ以上追加してください。", "slots");
        }

        var publishedVenues = published?.Slots.SelectMany(s => s.Venues).Select(v => v.CanonicalSpotId).ToHashSet(StringComparer.Ordinal) ?? [];
        // 改名で旧 ID から替えた会場は、公開中の会場の続きとして扱う（決定事項32）。
        publishedVenues.UnionWith(publishedVenues.Where(candidate.RenamedSpotIds.ContainsKey).Select(id => candidate.RenamedSpotIds[id]).ToList());
        for (var i = 0; i < draft.Slots.Count; i++)
        {
            var slot = draft.Slots[i];
            var path = $"slots[{i}]";
            var day = slot.OcDayId is { } dayId ? occurrence?.Days.FirstOrDefault(d => d.Id == dayId) : null;

            if (slot.OcDayId is null)
            {
                add(FindingSeverity.Blocking, "slot_day_required", "開催日を選んでください。", $"{path}.ocDayId");
            }
            else if (occurrence is not null && day is null)
            {
                add(FindingSeverity.Blocking, "slot_day_unpublished", "開催日が、公開する開催回に含まれていません。開催回を公開するか、開催日を選び直してください。", $"{path}.ocDayId");
            }

            // E08：時間方式・参加案内
            if (slot.TimeMode is null)
            {
                add(FindingSeverity.Blocking, "slot_time_mode_required", "時間方式（時間指定／終日）を選んでください。", $"{path}.timeMode");
            }

            if (slot.Participation is null)
            {
                add(FindingSeverity.Blocking, "slot_participation_required", "参加案内（開始時刻に集合／随時参加可）を選んでください。", $"{path}.participation");
            }

            var hours = day is null ? null : ValidHours(day.PublicStart, day.PublicEnd);
            if (slot.TimeMode == "fixed")
            {
                if (slot.Fixed?.Start is not { } start || slot.Fixed.End is not { } end)
                {
                    add(FindingSeverity.Blocking, "slot_time_required", "開始時刻と終了時刻を入力してください。", $"{path}.fixed");
                }
                else if (string.CompareOrdinal(end, start) <= 0)
                {
                    add(FindingSeverity.Blocking, "slot_time_order", "終了時刻は開始時刻より後にしてください。", $"{path}.fixed");
                }
                else if (hours is { } open && (string.CompareOrdinal(start, open.Start) < 0 || string.CompareOrdinal(end, open.End) > 0))
                {
                    // W01：一般公開時間の前後へはみ出す
                    add(FindingSeverity.Warning, "slot_outside_public_hours", $"一般公開時間（{open.Start}–{open.End}）の外にかかっています。意図した時間か確認してください。", $"{path}.fixed");
                }
            }
            else if (slot.TimeMode == "allDay" && day is not null && hours is null)
            {
                // E07：終日の参照元となる開催時間が無い。時刻を推定しない。
                add(FindingSeverity.Blocking, "slot_all_day_hours_missing", $"{day.Date:M月d日}の一般公開時間が登録されていないため、終日の時刻が決まりません。開催回の開催時間を登録して公開してください。", $"{path}.timeMode");
            }

            // E03：会場
            if (slot.Venues.Count == 0)
            {
                add(FindingSeverity.Blocking, "slot_venue_required", "会場を1つ以上追加してください。", $"{path}.venues");
            }

            var venueIds = new HashSet<string>(StringComparer.Ordinal);
            for (var j = 0; j < slot.Venues.Count; j++)
            {
                var venue = slot.Venues[j];
                var venuePath = $"{path}.venues[{j}]";
                if (!venueIds.Add(venue.CanonicalSpotId))
                {
                    add(FindingSeverity.Blocking, "slot_venue_duplicate", $"同じ会場（{venue.CanonicalSpotId}）が重複しています。", venuePath);
                    continue;
                }

                // E04：Spot。公開中でないSpotを自動で公開しない（RA-02）。
                if (!candidate.SpotRows.TryGetValue(venue.CanonicalSpotId, out var spotRow))
                {
                    add(FindingSeverity.Blocking, "venue_spot_missing", $"Spot「{venue.CanonicalSpotId}」が見つかりません。会場を選び直してください。", venuePath);
                }
                else if (!candidate.After.Spots.TryGetValue(venue.CanonicalSpotId, out var spot))
                {
                    add(FindingSeverity.Blocking, "venue_spot_unpublished", $"Spot「{PublishCandidate.SpotLabel(spotRow.Name, spotRow.CanonicalId)}」が公開されていません。Spotを公開するか、会場を変更してください。", venuePath);
                }
                else if (spot.Draft.Utilization == SpotUtilization.Withdrawn || spotRow.Utilization == SpotUtilization.Withdrawn)
                {
                    add(FindingSeverity.Blocking, "venue_spot_withdrawn", $"Spot「{PublishCandidate.SpotLabel(spot.Draft.Name, venue.CanonicalSpotId)}」は取り下げ済みです。会場を変更してください。", venuePath);
                }
                else if (spot.Draft.Utilization == SpotUtilization.NoNewSelection && !publishedVenues.Contains(venue.CanonicalSpotId))
                {
                    add(FindingSeverity.Blocking, "venue_spot_not_selectable", $"Spot「{PublishCandidate.SpotLabel(spot.Draft.Name, venue.CanonicalSpotId)}」は新規選択停止のため、新たに会場にできません。", venuePath);
                }
            }

            // W03：過去の枠を追加・日時変更して公開する（無変更の過去枠では警告しない）
            if (day?.Date is { } date && date < today)
            {
                var old = published?.Slots.FirstOrDefault(s => s.SlotId == slot.SlotId);
                if (old is null || old.OcDayId != slot.OcDayId || old.TimeMode != slot.TimeMode || old.Fixed != slot.Fixed)
                {
                    add(FindingSeverity.Warning, "slot_in_past", $"{date:M月d日}は過去の日付です。過去の枠を追加・変更して公開してよいか確認してください。", path);
                }
            }
        }
    }

    private static void ValidateOccurrence(PublishCandidate candidate, Guid occurrenceId, OccurrenceDraft draft, Add add, List<ValidationFinding> findings)
    {
        if (string.IsNullOrWhiteSpace(draft.Name))
        {
            add(FindingSeverity.Blocking, "occurrence_name_required", "開催回の名称を入力してください。", "name");
        }

        if (draft.Days.Count == 0)
        {
            add(FindingSeverity.Warning, "occurrence_no_days", "開催日がありません。イベントはこの開催回の枠を公開できません。", "days");
        }

        for (var i = 0; i < draft.Days.Count; i++)
        {
            var day = draft.Days[i];
            if ((day.PublicStart is null) != (day.PublicEnd is null))
            {
                add(FindingSeverity.Blocking, "day_hours_incomplete", $"{day.Date:M月d日}の一般公開時間は、開始と終了の両方を入力するか、両方とも空にしてください。", $"days[{i}]");
            }
            else if (day.PublicStart is { } start && day.PublicEnd is { } end && string.CompareOrdinal(end, start) <= 0)
            {
                add(FindingSeverity.Blocking, "day_hours_order", $"{day.Date:M月d日}の終了時刻は開始時刻より後にしてください。", $"days[{i}]");
            }
        }

        var previous = candidate.Before.Occurrences.TryGetValue(occurrenceId, out var before) ? before.Draft : null;

        // 公開中のイベントへの影響（08 OC-11）。終日枠の時刻は配信時にこの開催時間から解決される（28 S4-3）。
        foreach (var (eventId, (_, eventDraft)) in candidate.After.Events.Where(e => e.Value.Draft.OccurrenceId == occurrenceId))
        {
            var eventLabel = PublishCandidate.EventLabel(eventDraft.Title);
            var addToEvent = Adder(findings, PublishTargetKind.Event, eventId.ToString(), eventLabel);
            for (var i = 0; i < eventDraft.Slots.Count; i++)
            {
                var slot = eventDraft.Slots[i];
                if (slot.OcDayId is not { } dayId)
                {
                    continue;
                }

                var day = draft.Days.FirstOrDefault(d => d.Id == dayId);
                if (day is null)
                {
                    add(FindingSeverity.Blocking, "day_in_use_by_published_event", $"公開中のイベント「{eventLabel}」の枠が使っている開催日を削除しようとしています。", "days");
                    continue;
                }

                var hours = ValidHours(day.PublicStart, day.PublicEnd);
                var oldDay = previous?.Days.FirstOrDefault(d => d.Id == dayId);
                if (slot.TimeMode == "allDay")
                {
                    if (hours is null)
                    {
                        add(FindingSeverity.Blocking, "all_day_hours_removed", $"公開中のイベント「{eventLabel}」の終日枠（{day.Date:M月d日}）が参照する一般公開時間がなくなります。", "days");
                    }
                    else if (oldDay is null || oldDay.PublicStart != day.PublicStart || oldDay.PublicEnd != day.PublicEnd)
                    {
                        addToEvent(FindingSeverity.Info, "all_day_times_change", $"終日枠（{day.Date:M月d日}）の時刻が {Hours(oldDay)} から {hours.Value.Start}–{hours.Value.End} に変わります。", $"slots[{i}]");
                    }
                }
                else if (slot.TimeMode == "fixed" && hours is { } open && slot.Fixed is { Start: { } start, End: { } end }
                         && (string.CompareOrdinal(start, open.Start) < 0 || string.CompareOrdinal(end, open.End) > 0))
                {
                    addToEvent(FindingSeverity.Warning, "slot_outside_public_hours", $"{day.Date:M月d日}の枠（{start}–{end}）が新しい一般公開時間（{open.Start}–{open.End}）の外にかかります。", $"slots[{i}]");
                }

                if (day.Status == OcDayStatus.Cancelled && oldDay?.Status != OcDayStatus.Cancelled)
                {
                    addToEvent(FindingSeverity.Info, "day_cancelled", $"{day.Date:M月d日}の中止により、この枠も中止として表示されます。", $"slots[{i}]");
                }
            }
        }
    }

    private static void ValidateCategories(PublishCandidate candidate, IReadOnlyList<CategoryDraft> items, Add add)
    {
        for (var i = 0; i < items.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(items[i].Name))
            {
                add(FindingSeverity.Blocking, "category_name_required", "カテゴリ名が空です。", $"items[{i}]");
            }
        }

        foreach (var eventDraft in candidate.After.Events.Values.Select(e => e.Draft))
        {
            if (eventDraft.CategoryId is { } categoryId && items.All(c => c.Id != categoryId))
            {
                add(FindingSeverity.Blocking, "category_in_use", $"公開中のイベント「{PublishCandidate.EventLabel(eventDraft.Title)}」が使っているカテゴリが一覧にありません。", "items");
            }
        }
    }

    private static void ValidateSpot(PublishCandidate candidate, string canonicalId, SpotDraft draft, Add add)
    {
        if (string.IsNullOrWhiteSpace(draft.Name))
        {
            add(FindingSeverity.Blocking, "spot_name_required", "名称を入力してください。", "name");
        }

        // Spot の位置は公開中の地図の目的地Featureから得る（E2-5 §5.4）。地図が無い・ID が地図に無い Spot は公開しない（決定事項31 D2）。
        if (candidate.After.Map is not { } map)
        {
            add(FindingSeverity.Blocking, "spot_map_unpublished", "地図が公開されていません。Spot は地図を公開してから公開できます。", null);
        }
        else if (MapFeatureIndex.Parse(map.Dataset.Payload) is var index && !index.Features.TryGetValue(canonicalId, out var featureType))
        {
            add(FindingSeverity.Blocking, "undefined_spot_canonical_id", $"公開中の地図（v{map.Dataset.Version}）にこの ID の場所がありません。", null);
        }
        else if (!IdEntityKind.Destinations.Contains(featureType))
        {
            add(FindingSeverity.Blocking, "spot_not_destination_feature", $"この ID は地図の目的地（建物・正面入口・部屋・ランドマーク）ではなく {featureType} を指しています。", null);
        }
        else if (BuildingNameDiffers(index, canonicalId, draft.Name) is { } mapName)
        {
            add(FindingSeverity.Warning, "building_name_differs", BuildingNameMessage(draft.Name, mapName), "name");
        }

        // 名前空間の一意性と再利用禁止（E2-5 §5.5）。廃止した ID・旧 ID（alias）を spot として公開しない。
        switch (candidate.Reservations.Conflict(canonicalId, IdEntityKind.Spot))
        {
            case "reserved_id_retired":
                add(FindingSeverity.Blocking, "spot_id_retired", "この ID は廃止済みのため公開できません。廃止した ID は再利用できません。", null);
                break;
            case "reserved_id_alias":
                add(FindingSeverity.Blocking, "spot_id_is_alias", "この ID は旧 ID（alias）として予約されているため公開できません。", null);
                break;
            case "reserved_id_kind_conflict":
                add(FindingSeverity.Blocking, "spot_id_kind_conflict", "この ID は Spot の目的地にならない地図要素として公開されています。", null);
                break;
        }

        var users = candidate.After.Events.Values
            .Where(e => e.Draft.Slots.Any(s => s.Venues.Any(v => string.Equals(v.CanonicalSpotId, canonicalId, StringComparison.Ordinal))))
            .Select(e => PublishCandidate.EventLabel(e.Draft.Title)).ToList();
        if (users.Count > 0 && draft.Utilization == SpotUtilization.Withdrawn)
        {
            // 取り下げ済みの Spot は bundle に入らず、会場の参照が切れる（E2-5 改訂1 §2.1 条件7、EV-O2）。
            add(FindingSeverity.Blocking, "spot_withdrawn_in_use", $"公開中のイベント（{Summarize(users)}）がこのSpotを会場にしています。取り下げ済みにする前に、イベントの会場を変更して公開してください。", "utilization");
        }
        else if (users.Count > 0)
        {
            add(FindingSeverity.Info, "spot_used_by_published_events", $"公開中のイベント（{Summarize(users)}）の会場表示にも反映されます。", null);
        }

        if (draft.Utilization == SpotUtilization.NoNewSelection)
        {
            add(FindingSeverity.Info, "spot_no_new_selection", "新規選択停止として公開します。公開中のイベントの会場参照は維持します。", "utilization");
        }
        // 種別のない Spot は公開しない（nexus-mobile E2-5 O-2c C4。候補は 2026-11-02 に承認済み、決定事項33）。
        // 契約上は null 可のままで、iOS は null・未知の値では種別を表示しない。
        if (draft.Kind is null)
        {
            add(FindingSeverity.Blocking, "spot_kind_missing", "種別が未設定です。種別（教室／施設／サービス）を選んでから公開してください。", "kind");
        }

        // 説明文の警告（spot_description_pending_supply）は 2026-12-11 に外した。供給体制（NexusMobile #49）は 2026-11-25 に決まり、
        // 建物の説明文は U-2 の体制で確定してから公開する（NexusMobile E6-6 U-2、決定事項38）。
    }

    /// <summary>
    /// 地図の公開・復旧（29 M1-D5、決定事項31）。公開判定の検証（MapDatasetValidator の公開モード）に、承認済み設定・版ごとの根拠・
    /// 公開後の Spot と ID 予約表を渡す。不足する値を推測で補わない（不足は検証器が missing_validation_context で止める）。
    /// </summary>
    private void ValidateMap(PublishCandidate candidate, MapDataset dataset, Add add)
    {
        var context = new DatasetValidationContext { ForPublication = true };
        context = mapSettings.Load()?.ApplyTo(context) ?? context;
        if (dataset.ValidationEvidence is { } evidence)
        {
            context = MapDatasetEvidence.Parse(evidence).ApplyTo(context);
        }

        // 公開後の Spot と、その旧 ID（alias）。DB の行 ID は検証器の中で対応付けに使うだけなので、ここで割り振る。
        var spotIds = candidate.After.Spots.Keys.ToDictionary(id => id, _ => Guid.NewGuid(), StringComparer.Ordinal);
        context = context with
        {
            DatabaseSpots = spotIds.Select(s => new SpotIdentity(s.Value, s.Key, IsPublished: true)).ToList(),
            PublishedNavigationSpotIds = spotIds.Keys.ToList(),
            Aliases = candidate.Reservations.Aliases
                .Where(a => spotIds.ContainsKey(a.CanonicalId))
                .Select(a => new SpotAlias(a.Alias, spotIds[a.CanonicalId])).ToList(),
            OtherReservedCanonicalIds = [],
            ReservedIds = candidate.Reservations.ToValidationContext(),
        };

        var result = mapValidator.Validate(dataset.Payload, context);
        foreach (var error in result.Errors.Take(MapErrorLimit))
        {
            add(FindingSeverity.Blocking, $"map_{error.Code}", error.CanonicalId is null ? error.Message : $"{error.Message}（{error.CanonicalId}）", error.Path);
        }

        if (result.Errors.Count > MapErrorLimit)
        {
            add(FindingSeverity.Blocking, "map_more_errors", $"ほかに{result.Errors.Count - MapErrorLimit}件の問題があります。", null);
        }

        // 屋内の形の警告・情報（nexus-mobile E1-4 改訂5 §8）。1種類が多くても、ほかの種類が隠れないようコードごとに上限を設ける。
        AddNotices(FindingSeverity.Warning, result.Warnings);
        AddNotices(FindingSeverity.Info, result.Infos);
        void AddNotices(string severity, IReadOnlyList<MapFinding> notices)
        {
            foreach (var group in notices.GroupBy(n => n.Code))
            {
                foreach (var notice in group.Take(MapErrorLimit))
                {
                    add(severity, $"map_{notice.Code}", notice.CanonicalId is null ? notice.Message : $"{notice.Message}（{notice.CanonicalId}）", notice.Path);
                }

                if (group.Count() > MapErrorLimit)
                {
                    add(severity, $"map_{group.Key}", $"同じ種類の所見がほかに{group.Count() - MapErrorLimit}件あります。", null);
                }
            }
        }

        if (result.Errors.Count == 0)
        {
            // 公開後も残る建物の Spot と、新しい地図の建物名の食い違い（E2-5 O-1c）。同じ候補で公開する Spot は Spot 側で警告する。
            var index = MapFeatureIndex.Parse(dataset.Payload);
            var publishing = candidate.Items.Where(i => i.Entry.TargetKind == PublishTargetKind.Spot).Select(i => i.Entry.TargetId).ToHashSet(StringComparer.Ordinal);
            foreach (var (id, (_, spot)) in candidate.After.Spots.OrderBy(s => s.Key, StringComparer.Ordinal))
            {
                if (!publishing.Contains(id) && spot.Utilization != SpotUtilization.Withdrawn && BuildingNameDiffers(index, id, spot.Name) is { } mapName)
                {
                    add(FindingSeverity.Warning, "building_name_differs", $"{id}：{BuildingNameMessage(spot.Name, mapName)}", null);
                }
            }
        }
    }

    /// <summary>
    /// 建物を指す Spot の名称と、同じ ID の building Feature の name が異なるとき、地図側の名前を返す（E2-5 O-1c）。
    /// 表示名の原本間の不一致を見つけるための警告で、公開は止めない。前後の空白だけの違いは同じとみなす。
    /// </summary>
    private static string? BuildingNameDiffers(MapFeatureIndex index, string canonicalId, string? spotName)
        => index.BuildingNames.TryGetValue(canonicalId, out var mapName) && !string.IsNullOrWhiteSpace(spotName)
           && !string.Equals(spotName.Trim(), mapName?.Trim(), StringComparison.Ordinal)
            ? mapName ?? "（名前なし）"
            : null;

    private static string BuildingNameMessage(string? spotName, string mapName)
        => $"Spot の名称「{spotName?.Trim()}」と地図の建物名「{mapName}」が異なります。この建物を目的地として示すときは Spot の名称、ほかの地点の所在（例「{mapName}・2F」）には地図の建物名が使われます。意図した違いか確認してください。";

    /// <summary>開始・終了が揃っていて前後が正しい開催時間。</summary>
    private static (string Start, string End)? ValidHours(string? start, string? end)
        => start is not null && end is not null && string.CompareOrdinal(end, start) > 0 ? (start, end) : null;

    private static string Hours(OcDayDraft? day)
        => day is { PublicStart: { } start, PublicEnd: { } end } ? $"{start}–{end}" : "未公開";

    private static string Summarize(IReadOnlyList<string> labels)
        => labels.Count <= 3 ? string.Join("、", labels) : $"{string.Join("、", labels.Take(3))} ほか{labels.Count - 3}件";
}
