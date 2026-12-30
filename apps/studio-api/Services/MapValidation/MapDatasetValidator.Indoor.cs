using System.Globalization;
using NetTopologySuite.Geometries;
using NetTopologySuite.Operation.Overlay;
using NetTopologySuite.Operation.OverlayNG;

namespace StudioApi.Services.MapValidation;

/// <summary>屋内の階・区画・開口・階段の遷移の検査（nexus-mobile E1-4 改訂5 §8。payload 契約 2.2.0）。</summary>
public sealed partial class MapDatasetValidator
{
    /// <summary>
    /// ID を mb_1f_ のまま使い、所属する階だけを mb_b1f にする部屋（E1-4 改訂5 §6、2026-12-30 オーナー決定）。
    /// 例外はこの8件との完全一致だけで、接頭辞による広い例外にはしない。
    /// </summary>
    private static readonly HashSet<string> BasementRoomIds = new(StringComparer.Ordinal)
    {
        "mb_1f_cl_001", "mb_1f_rm_001", "mb_1f_rm_002", "mb_1f_rm_003", "mb_1f_rm_004", "mb_1f_rm_005", "mb_1f_wc_001", "mb_1f_wc_002",
    };
    private const string BasementFloorId = "mb_b1f";

    /// <summary>階の形を表す種別。1件でもある階には、高さ・外形・座標変換の根拠が要る。</summary>
    private static readonly HashSet<string> IndoorShapeTypes = new(StringComparer.Ordinal) { "floor_outline", "indoor_area", "opening" };

    /// <summary>
    /// 座標を小数6桁に丸めるだけで生じうるずれ（m）。1点で最大約0.07 m、2点の間で約0.14 m になる。これ以下のずれは測量の誤りと区別できない。
    /// 許容値ではない。許容値は実測後に決める（E1-4 改訂5 §8 の9）ため、これを超えるずれは大きさを添えて警告するだけにする。
    /// </summary>
    private const double RoundingNoiseMetres = 0.15;

    /// <summary>公開を止める検査（§8 の1〜5）。</summary>
    private static void CheckIndoor(Dictionary<string, Feature> features, Dictionary<string, Floor> floors, AddError error)
    {
        var needsHeight = new HashSet<string>(StringComparer.Ordinal);
        var drawnRooms = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in features.Values)
        {
            if (IndoorShapeTypes.Contains(f.Type)) needsHeight.Add(Text(f.Properties, "floor_id"));
            if (f.Type == "indoor_area" && f.Properties.TryGetProperty("room_id", out var roomValue))
            {
                var roomId = roomValue.GetString()!;
                SameFloor(f, Resolve(features, f, roomId, "room_id", "room", error), "room_id");
                if (!drawnRooms.Add(roomId)) error("duplicate_room_area", f.Path + "/properties/room_id", $"部屋 {roomId} を指す区画が2件以上あります。", f.Id);
            }
            if (f.Type == "opening")
                foreach (var areaId in f.Properties.GetProperty("area_ids").EnumerateArray())
                    SameFloor(f, Resolve(features, f, areaId.GetString()!, "area_ids", "indoor_area", error), "area_ids");
            if (f.Type == "indoor_transition") CheckTransition(f);
        }

        foreach (var (id, floor) in floors)
        {
            if (needsHeight.Contains(id) && floor.Height is null)
                error("missing_floor_height", floor.Path, "屋内の形か階段がある階には relative_height_m が必要です。", id);
            var shapes = features.Values.Where(f => IndoorShapeTypes.Contains(f.Type) && Text(f.Properties, "floor_id") == id).ToList();
            var outlines = shapes.Where(f => f.Type == "floor_outline").ToList();
            if (shapes.Count > 0 && outlines.Count == 0)
                error("missing_floor_outline", floor.Path, "区画か開口がある階には、階の外形（floor_outline）が1件必要です。", id);
            foreach (var extra in outlines.Skip(1))
                error("duplicate_floor_outline", extra.Path, "階の外形は1つの階に1件だけです。", extra.Id);
        }
        foreach (var entrance in features.Values.Where(f => f.Type == "formal_entrance" && f.Properties.GetProperty("is_primary").GetBoolean()))
            if (floors.TryGetValue(Text(entrance.Properties, "floor_id"), out var floor) && floor.Height is { } height && height != 0)
                error("primary_entrance_floor_height", floor.Path + "/relative_height_m", "代表入口がある階の relative_height_m は 0 が必要です。", Text(entrance.Properties, "floor_id"));

        void SameFloor(Feature source, Feature? target, string property)
        {
            if (target is not null && Text(target.Properties, "floor_id") != Text(source.Properties, "floor_id"))
                error("parent_id_mismatch", source.Path + "/properties/" + property, $"参照先 {target.Id} のフロアが一致しません。", source.Id);
        }

        void CheckTransition(Feature f)
        {
            var from = Resolve(features, f, Text(f.Properties, "from_node_id"), "from_node_id", "indoor_node", error);
            var to = Resolve(features, f, Text(f.Properties, "to_node_id"), "to_node_id", "indoor_node", error);
            foreach (var (node, property) in new[] { (from, "from_node_id"), (to, "to_node_id") })
            {
                if (node is null) continue;
                needsHeight.Add(Text(node.Properties, "floor_id"));
                if (Text(node.Properties, "building_id") != Text(f.Properties, "building_id"))
                    error("parent_id_mismatch", f.Path + "/properties/" + property, "階段とノードの建物が一致しません。", f.Id);
                if (Text(node.Properties, "node_kind") != "transition")
                    error("transition_node_kind", f.Path + "/properties/" + property, "階段の両端のノードの node_kind は transition が必要です。", f.Id);
            }
            if (from is not null && to is not null)
            {
                if (Text(from.Properties, "floor_id") == Text(to.Properties, "floor_id"))
                    error("transition_same_floor", f.Path, "階段の両端が同じ階です。", f.Id);
                else if (Height(floors, from) is { } low && Height(floors, to) is { } high && low >= high)
                    error("transition_direction", f.Path, "階段は低い階（from_node_id）から高い階（to_node_id）の順に書く必要があります。", f.Id);
            }
            if (f.Geometry is not LineString line) return;
            if ((from?.Geometry is Point first && !line.StartPoint.EqualsExact(first)) || (to?.Geometry is Point last && !line.EndPoint.EqualsExact(last)))
                error("path_endpoint_mismatch", f.Path + "/geometry", "階段の端点が接続ノードの座標と一致しません。", f.Id);
            if (f.Properties.GetProperty("segments").GetArrayLength() != line.NumPoints - 1)
                error("segment_count_mismatch", f.Path + "/properties/segments", "segments の数は「中心線の座標の数 − 1」が必要です。", f.Id);
            if (StepCount(f) < 1)
                error("stairs_without_steps", f.Path + "/properties/segments", "階段の段数の合計は1以上が必要です。", f.Id);
        }
    }

    /// <summary>公開を止めない所見（§8 の7〜10）。測った値の大きさを添え、合否は決めない。</summary>
    /// <param name="hasTransitions">階段の遷移を書ける契約（2.2.0）か。2.0.0 では、遷移のないノードを警告しない。</param>
    private static void NoteIndoor(Dictionary<string, Feature> features, Dictionary<string, Floor> floors, bool hasTransitions, AddError warn, AddError info)
    {
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in features.Values.Where(f => f.Type == "indoor_transition"))
        {
            var ends = new[] { Text(f.Properties, "from_node_id"), Text(f.Properties, "to_node_id") };
            used.UnionWith(ends);
            // 1段の高さの範囲は実測後に決める。それまでは計算した値を示すだけにする。
            if (features.TryGetValue(ends[0], out var from) && features.TryGetValue(ends[1], out var to) && StepCount(f) is >= 1 and var steps &&
                Height(floors, from) is { } low && Height(floors, to) is { } high && high > low)
                info("stair_step_height", f.Path, Invariant($"1段の高さは約 {(high - low) / steps:0.000} m です（高さの差 {high - low:0.###} m、{steps:0} 段）。実測と合うか確認してください。"), f.Id);
        }
        if (hasTransitions)
            foreach (var f in features.Values.Where(f => f.Type == "indoor_node" && Text(f.Properties, "node_kind") == "transition" && !used.Contains(f.Id)))
                warn("unused_transition_node", f.Path, "node_kind が transition ですが、どの階段からも使われていません。", f.Id);

        foreach (var onFloor in features.Values.Where(f => IndoorShapeTypes.Contains(f.Type) && f.Geometry is { IsValid: true, IsEmpty: false })
            .GroupBy(f => Text(f.Properties, "floor_id"), StringComparer.Ordinal))
        {
            var corner = onFloor.First().Geometry!.Coordinate;
            var shapes = onFloor.ToDictionary(f => f.Id, f => DatasetGeometry.ToMetres(f.Geometry!, new(corner.X, corner.Y)), StringComparer.Ordinal);
            var outlines = onFloor.Where(f => f.Type == "floor_outline").ToList();
            var areas = onFloor.Where(f => f.Type == "indoor_area").ToList();
            foreach (var outline in outlines.Where(f => Text(f.Properties, "coverage") == "partial"))
                info("partial_floor_outline", outline.Path, "調べた範囲だけの外形です。形の端は外壁として描かれません。", outline.Id);

            for (var i = 0; i < areas.Count; i++)
            {
                var area = areas[i];
                if (outlines.Count == 1)
                {
                    var outside = OverlayNGRobust.Overlay(shapes[area.Id], shapes[outlines[0].Id], SpatialFunction.Difference);
                    var distance = outside.IsEmpty ? 0 : outside.Coordinates.Max(c => shapes[outlines[0].Id].Distance(outside.Factory.CreatePoint(c)));
                    if (distance > RoundingNoiseMetres)
                        warn("area_outside_floor_outline", area.Path + "/geometry", Invariant($"区画が階の外形から最大 {distance:0.00} m はみ出しています。"), area.Id);
                }
                foreach (var other in areas.Skip(i + 1))
                {
                    if (MayOverlap(area, other)) continue;
                    var overlap = OverlayNGRobust.Overlay(shapes[area.Id], shapes[other.Id], SpatialFunction.Intersection);
                    // 丸めだけで生じる細い重なりを除くため、幅で判断する。
                    if (!overlap.Buffer(-RoundingNoiseMetres / 2).IsEmpty)
                        warn("areas_overlap", other.Path + "/geometry", Invariant($"区画 {area.Id} と約 {overlap.Area:0.0} m² 重なっています。"), other.Id);
                }
            }

            foreach (var opening in onFloor.Where(f => f.Type == "opening"))
                foreach (var areaId in opening.Properties.GetProperty("area_ids").EnumerateArray().Select(a => a.GetString()!))
                {
                    if (!shapes.TryGetValue(areaId, out var area) || area is not Polygon) continue;
                    var distance = shapes[opening.Id].Coordinates.Max(c => area.Boundary.Distance(area.Factory.CreatePoint(c)));
                    if (distance > RoundingNoiseMetres)
                        warn("opening_off_area_boundary", opening.Path + "/geometry", Invariant($"開口が区画 {areaId} の境界から最大 {distance:0.00} m 離れています。"), opening.Id);
                }
        }

        // 重ねてよいのは、廊下の上に置く自販機などの目印だけ（§5.2）。
        static bool MayOverlap(Feature a, Feature b) => (Text(a.Properties, "area_kind"), Text(b.Properties, "area_kind")) is ("corridor", "fixture") or ("fixture", "corridor");
        static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
    }

    private static double? Height(Dictionary<string, Floor> floors, Feature node) => node.Properties.TryGetProperty("floor_id", out var id) ? floors.GetValueOrDefault(id.GetString()!)?.Height : null;

    /// <summary>段数の合計。スキーマは 6.0 のような表記も整数として許すため、double で読む。</summary>
    private static double StepCount(Feature stairs) => stairs.Properties.GetProperty("segments").EnumerateArray().Sum(s => s.GetProperty("step_count").GetDouble());
}
