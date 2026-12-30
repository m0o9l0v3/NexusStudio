using System.Text.Json;
using System.Text.Json.Nodes;
using StudioApi.Services.MapValidation;

namespace StudioApi.Tests;

/// <summary>
/// 屋内の階・区画・開口・階段の遷移の検査（nexus-mobile E1-4 改訂5 §6・§8、payload 契約 2.2.0）。
/// 正常例（座標と寸法は架空）を1点だけ壊し、対応する所見が出ることを確かめる。
/// </summary>
public sealed class IndoorMapValidationTests
{
    internal static string FixturePayload => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures/map-dataset-indoor.json"));

    // フィクスチャに合わせた、形を確かめるための値（実測値ではない）。
    internal const string Evidence = """
        {
          "expectedPathSeconds": { "campus_e_012": 15, "mb_1f_e_001": 8, "mb_1f_e_002": 8, "mb_2f_e_001": 5, "mb_b1f_e_001": 7 },
          "floorTransforms": {
            "mb_1f": { "roundTripMaxMetres": 0.01, "fitRmsMetres": 1, "fitMaxMetres": 1, "checkMaxMetres": 1, "roundingMaxMetres": 0.01 },
            "mb_2f": { "roundTripMaxMetres": 0.01, "fitRmsMetres": 1, "fitMaxMetres": 1, "checkMaxMetres": 1, "roundingMaxMetres": 0.01 },
            "mb_b1f": { "roundTripMaxMetres": 0.01, "fitRmsMetres": 1, "fitMaxMetres": 1, "checkMaxMetres": 1, "roundingMaxMetres": 0.01 }
          }
        }
        """;

    private static readonly MapDatasetValidator Validator = new();

    private static JsonObject Fixture() => JsonNode.Parse(FixturePayload)!.AsObject();
    private static JsonArray Features(JsonObject data) => data["features"]!.AsArray();
    private static JsonObject Feature(JsonObject data, string id) => Features(data).Single(f => f!["id"]!.GetValue<string>() == id)!.AsObject();
    private static JsonObject Properties(JsonObject data, string id) => Feature(data, id)["properties"]!.AsObject();
    private static JsonArray Coordinates(JsonObject data, string id) => Feature(data, id)["geometry"]!["coordinates"]!.AsArray();
    private static JsonObject Floor(JsonObject data, string id) => data["nexus"]!["floors"]!.AsArray().Single(f => f!["id"]!.GetValue<string>() == id)!.AsObject();

    private static JsonObject Copy(JsonObject data, string id, string newId)
    {
        var copy = Feature(data, id).DeepClone().AsObject();
        copy["id"] = newId;
        Features(data).Add(copy);
        return copy;
    }

    private static DatasetValidationContext Context() => MapDatasetEvidence.Parse(Evidence).ApplyTo(new()
    {
        ForPublication = true,
        StartNodeIds = ["campus_n_020"],
        CampusBoundaryGeoJson = """{"type":"Polygon","coordinates":[[[141.68,42.77],[141.69,42.77],[141.69,42.78],[141.68,42.78],[141.68,42.77]]]}""",
        EnuOrigin = new(141.68, 42.77), EntranceMaxGapMetres = 5, PathDistanceToleranceMetres = 1,
        DatabaseSpots = [], PublishedNavigationSpotIds = [], Aliases = [], OtherReservedCanonicalIds = [], ReservedIds = [],
    });

    private static DatasetValidationResult Validate(JsonObject data, DatasetValidationContext? context = null) => Validator.Validate(data.ToJsonString(), context ?? Context());
    private static string Report(DatasetValidationResult result) => string.Join("\n", result.Errors.Concat(result.Warnings));

    [Fact]
    public void Example_CanBePublishedWithoutWarnings()
    {
        var result = Validate(Fixture());

        Assert.True(result.CanPublish, Report(result));
        Assert.Empty(result.Warnings);
        Assert.Equal(["mb_b1f_ol_001", "mb_tr_001", "mb_tr_002"], result.Infos.Select(i => i.CanonicalId).Order(StringComparer.Ordinal));
        // 高さの差 1.8 m ÷ 11 段。
        Assert.Contains("0.164 m", result.Infos.Single(i => i.CanonicalId == "mb_tr_001").Message);
    }

    [Theory]
    // 1：参照と所属
    [InlineData("area_missing_floor", "undefined_reference", "mb_2f_sp_001")]
    [InlineData("area_id_floor_mismatch", "parent_id_mismatch", "mb_2f_sp_001")]
    [InlineData("outline_id_floor_mismatch", "parent_id_mismatch", "mb_2f_ol_001")]
    [InlineData("opening_id_floor_mismatch", "parent_id_mismatch", "mb_2f_op_001")]
    [InlineData("transition_id_building_mismatch", "parent_id_mismatch", "mb_tr_001")]
    [InlineData("area_room_missing", "undefined_reference", "mb_2f_sp_003")]
    [InlineData("area_room_other_floor", "parent_id_mismatch", "mb_2f_sp_003")]
    [InlineData("opening_area_missing", "undefined_reference", "mb_2f_op_001")]
    [InlineData("opening_area_other_floor", "parent_id_mismatch", "mb_2f_op_001")]
    [InlineData("transition_node_missing", "undefined_reference", "mb_tr_001")]
    [InlineData("basement_room_on_entrance_floor", "parent_id_mismatch", "mb_1f_wc_002")]
    [InlineData("other_room_with_entrance_floor_id", "parent_id_mismatch", "mb_1f_wc_003")]
    [InlineData("basement_node_with_entrance_floor_id", "parent_id_mismatch", "mb_1f_n_009")]
    // 2：高さ
    [InlineData("height_missing", "missing_floor_height", "mb_2f")]
    [InlineData("height_missing_without_shapes", "missing_floor_height", "mb_2f")]
    [InlineData("primary_floor_not_zero", "primary_entrance_floor_height", "mb_1f")]
    // 3：外形と部屋の区画は1件
    [InlineData("outline_twice", "duplicate_floor_outline", "mb_2f_ol_002")]
    [InlineData("outline_missing", "missing_floor_outline", "mb_2f")]
    [InlineData("room_area_twice", "duplicate_room_area", "mb_2f_sp_009")]
    // 4：遷移の両端
    [InlineData("transition_reversed", "transition_direction", "mb_tr_001")]
    [InlineData("transition_same_height", "transition_direction", "mb_tr_001")]
    [InlineData("transition_same_floor", "transition_same_floor", "mb_tr_001")]
    [InlineData("transition_node_kind", "transition_node_kind", "mb_tr_001")]
    [InlineData("transition_endpoint", "path_endpoint_mismatch", "mb_tr_001")]
    // 5：段数
    [InlineData("segments_short", "segment_count_mismatch", "mb_tr_001")]
    [InlineData("no_steps", "stairs_without_steps", "mb_tr_001")]
    // 6：経路
    [InlineData("transition_removed", "isolated_node_or_unreachable", "mb_2f_n_002")]
    [InlineData("transition_downward_only", "unreachable_node", "mb_2f_n_002")]
    public void BrokenIndoorData_IsAnError(string kind, string code, string id)
    {
        var data = Fixture();
        switch (kind)
        {
            case "area_missing_floor": Properties(data, id)["floor_id"] = "mb_3f"; break;
            case "area_id_floor_mismatch": case "outline_id_floor_mismatch": case "opening_id_floor_mismatch": Properties(data, id)["floor_id"] = "mb_1f"; break;
            case "transition_id_building_mismatch": Properties(data, id)["building_id"] = "ptb"; break;
            case "area_room_missing": Properties(data, id)["room_id"] = "mb_2f_cl_009"; break;
            case "area_room_other_floor": Properties(data, id)["room_id"] = "mb_1f_wc_002"; break;
            case "opening_area_missing": Properties(data, id)["area_ids"] = new JsonArray("mb_2f_sp_099"); break;
            case "opening_area_other_floor": Properties(data, id)["area_ids"] = new JsonArray("mb_2f_sp_001", "mb_1f_sp_001"); break;
            case "transition_node_missing": Properties(data, id)["to_node_id"] = "mb_2f_n_099"; break;
            case "basement_room_on_entrance_floor":
                Properties(data, id)["floor_id"] = "mb_1f"; Properties(data, id).Remove("access_node_id"); break;
            case "other_room_with_entrance_floor_id": Copy(data, "mb_1f_wc_002", id); break;
            case "basement_node_with_entrance_floor_id": Copy(data, "mb_b1f_n_002", id); break;
            case "height_missing": Floor(data, id).Remove("relative_height_m"); break;
            // 形が無くても、階段の端がある階には高さが要る。
            case "height_missing_without_shapes":
                Floor(data, id).Remove("relative_height_m");
                foreach (var shape in Features(data).Where(f => f!["id"]!.GetValue<string>() is var s && (s.StartsWith("mb_2f_ol", StringComparison.Ordinal) || s.StartsWith("mb_2f_sp", StringComparison.Ordinal) || s.StartsWith("mb_2f_op", StringComparison.Ordinal))).ToList())
                    Features(data).Remove(shape);
                break;
            case "primary_floor_not_zero": Floor(data, id)["relative_height_m"] = 0.5; break;
            case "outline_twice": Copy(data, "mb_2f_ol_001", id); break;
            case "outline_missing": Features(data).Remove(Feature(data, "mb_2f_ol_001")); break;
            case "room_area_twice": Copy(data, "mb_2f_sp_003", id); break;
            case "transition_reversed":
                (Properties(data, id)["from_node_id"], Properties(data, id)["to_node_id"]) = ("mb_2f_n_001", "mb_1f_n_002");
                var reversed = new JsonArray(Coordinates(data, id).Reverse().Select(p => p!.DeepClone()).ToArray());
                Feature(data, id)["geometry"]!["coordinates"] = reversed;
                break;
            case "transition_same_height": Floor(data, "mb_2f")["relative_height_m"] = 0; break;
            case "transition_same_floor": Properties(data, id)["to_node_id"] = "mb_1f_n_003"; break;
            case "transition_node_kind": Properties(data, "mb_1f_n_002")["node_kind"] = "junction"; break;
            case "transition_endpoint": Coordinates(data, id)[0]![0] = 141.68111; break;
            case "segments_short": Properties(data, id)["segments"]!.AsArray().RemoveAt(2); break;
            case "no_steps": foreach (var segment in Properties(data, id)["segments"]!.AsArray()) segment!["step_count"] = 0; break;
            case "transition_removed": Features(data).Remove(Feature(data, "mb_tr_001")); code = "unreachable_node"; break;
            // 通れるのが 1階→2階 だけなら到達できる。2階から出発して初めて、1階へ戻れないことが分かる。
            case "transition_downward_only":
                Properties(data, "mb_tr_001")["bidirectional"] = false;
                Assert.True(Validate(data).CanPublish);
                var fromUpstairs = Validate(data, Context() with { StartNodeIds = ["mb_2f_n_001"] });
                Assert.Contains(fromUpstairs.Errors, e => e.Code == code && e.CanonicalId == "campus_n_020");
                return;
            default: throw new ArgumentException(kind);
        }

        var result = Validate(data);
        Assert.False(result.CanPublish);
        Assert.True(result.Errors.Any(e => e.Code == code && e.CanonicalId == id), Report(result));
    }

    [Theory]
    [InlineData("unused_transition_node", "unused_transition_node", "mb_2f_n_002")]
    [InlineData("area_outside", "area_outside_floor_outline", "mb_2f_sp_003")]
    [InlineData("areas_overlap", "areas_overlap", "mb_2f_sp_003")]
    [InlineData("fixture_on_room", "areas_overlap", "mb_1f_sp_004")]
    [InlineData("opening_off", "opening_off_area_boundary", "mb_2f_op_001")]
    public void SuspiciousIndoorData_IsAWarningAndCanBePublished(string kind, string code, string id)
    {
        var data = Fixture();
        // 緯度 0.00001 度は約 1.11 m。
        void MoveNorth(string feature, int[] points, double degrees)
        {
            var coordinates = Coordinates(data, feature);
            var ring = Feature(data, feature)["geometry"]!["type"]!.GetValue<string>() == "Polygon" ? coordinates[0]!.AsArray() : coordinates;
            foreach (var i in points) ring[i]![1] = Math.Round(ring[i]![1]!.GetValue<double>() + degrees, 6);
        }

        switch (kind)
        {
            case "unused_transition_node":
                Properties(data, id)["node_kind"] = "transition"; Properties(data, "mb_2f_cl_002").Remove("access_node_id"); break;
            case "area_outside": MoveNorth(id, [2, 3], 0.00001); break;
            case "areas_overlap": MoveNorth(id, [0, 1, 4], -0.00001); break;
            case "fixture_on_room": Properties(data, "mb_1f_sp_001")["area_kind"] = "non_public"; break;
            case "opening_off": MoveNorth(id, [0, 1], 0.00001); break;
        }

        var result = Validate(data);
        Assert.True(result.CanPublish, Report(result));
        // 教室の区画を動かすと、その境界にある扉も離れるため、扉の警告も一緒に出る。
        var others = result.Warnings.Where(w => (w.Code, w.CanonicalId) != (code, id)).Select(w => w.Code);
        Assert.Equal(kind == "areas_overlap" ? ["opening_off_area_boundary"] : [], others);
        var warning = result.Warnings.First(w => (w.Code, w.CanonicalId) == (code, id));
        if (kind is "area_outside" or "opening_off") Assert.Contains("1.11 m", warning.Message);
    }

    /// <summary>小数6桁への丸めで生じる程度のずれは、測量の誤りとして示さない。</summary>
    [Fact]
    public void RoundingSizedGaps_AreNotWarned()
    {
        var data = Fixture();
        foreach (var i in new[] { 0, 1, 4 })
        {
            var point = Coordinates(data, "mb_2f_sp_003")[0]![i]!;
            point[1] = Math.Round(point[1]!.GetValue<double>() - 0.000001, 6);
        }

        Assert.Empty(Validate(data).Warnings);
    }

    /// <summary>屋内の形がある階は、座標変換なしにできない（改訂5 §8、決定事項37）。</summary>
    [Fact]
    public void FloorWithIndoorShapes_CannotSkipTheTransformEvidence()
    {
        var data = Fixture();
        // 昇降口から経路を外し、入口と同じ座標のノードだけにしても、形が残っていれば免除しない。
        foreach (var id in new[] { "mb_1f_e_001", "mb_1f_e_002", "mb_1f_n_002", "mb_1f_n_003", "mb_tr_001", "mb_tr_002" }) Features(data).Remove(Feature(data, id));
        Feature(data, "mb_1f_n_001")["geometry"]!["coordinates"] = Coordinates(data, "mb_ent_001").DeepClone();
        var context = Context();
        var exempt = context with { FloorsWithoutTransform = ["mb_1f"], FloorTransforms = context.FloorTransforms!.Where(t => t.Key != "mb_1f").ToDictionary() };

        Assert.Contains(Validate(data, exempt).Errors, e => e.Code == "transform_exemption_invalid" && e.CanonicalId == "mb_1f");
    }

    /// <summary>地下1階の8件の例外は、契約の版によらず効く。</summary>
    [Fact]
    public void BasementRoomRule_AlsoAppliesToContract200()
    {
        var data = JsonNode.Parse(MapImportTests.FixturePayload)!.AsObject();
        Feature(data, "mb_1f_cl_002")["id"] = "mb_1f_cl_001";

        Assert.Contains(Validator.Validate(data.ToJsonString()).Errors, e => e.Code == "parent_id_mismatch" && e.CanonicalId == "mb_1f_cl_001");
    }

    /// <summary>例外にする8件は、対応表（決定事項26）で mb_1f に属する部屋の全件と一致する。</summary>
    [Fact]
    public void BasementRooms_AreExactlyTheRegisteredMb1fRooms()
    {
        var rooms = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Fixtures/room-canonical-ids.csv")).Select(l => l.Split(',')).Where(c => c.Length > 3 && c[3] == "mb_1f").Select(c => c[1]).ToList();
        Assert.Equal(8, rooms.Count);
        foreach (var room in rooms)
        {
            var data = Fixture();
            Feature(data, "mb_1f_wc_002")["id"] = room;
            Properties(data, room)["room_type"] = room.Split('_')[2];
            Properties(data, "mb_b1f_sp_003")["room_id"] = room;
            var result = Validate(data);
            Assert.True(result.CanPublish, $"{room}\n{Report(result)}");
        }
    }

    [Fact]
    public void StepCount_AcceptsIntegersWrittenWithADecimalPoint()
    {
        var payload = FixturePayload.Replace("\"step_count\": 6", "\"step_count\": 6.0", StringComparison.Ordinal);
        Assert.Contains("6.0", payload);
        Assert.True(Validator.Validate(payload, Context()).CanPublish);
    }
}
