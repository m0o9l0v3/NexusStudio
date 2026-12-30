using System.Security.Cryptography;
using Xunit;

namespace StudioApi.Tests;

/// <summary>
/// docs/schemas/map-dataset-geojson-v2.schema.json は nexus-mobile からpinしたコピー（15 v02 §3.1）。
/// GeoJSON payload 契約 2.0.0・2.2.0（nexus-mobile E1-4 改訂1・改訂5）。v1 のコピーは記録として残し、読み込まない。
/// Studio側で契約を緩めていないことを、埋め込みリソースのSHA-256で機械的に確認する。
/// nexus-mobile側でSchemaが更新された場合は、コピーとこのhashの両方を意図的に更新すること。
/// </summary>
public sealed class PinnedSchemaHashTests
{
    // nexus-mobile/docs/schemas/map-dataset-geojson-v2.schema.json の SHA-256（2026-12-30、nexus-mobile の E1-4 改訂5 反映でpin）。
    private const string ExpectedSha256 = "e30461e7ab5da94d1c99c18a12d948a909df98f04935f4fd4e785bf9288f1f4c";

    [Fact]
    public void EmbeddedMapDatasetSchema_MatchesPinnedNexusMobileHash()
    {
        using var stream = typeof(StudioApi.Services.MapValidation.MapDatasetValidator).Assembly
            .GetManifestResourceStream("StudioApi.MapDatasetSchema.json");
        Assert.NotNull(stream);
        var hash = Convert.ToHexString(SHA256.HashData(stream!)).ToLowerInvariant();
        Assert.Equal(ExpectedSha256, hash);
    }
}
