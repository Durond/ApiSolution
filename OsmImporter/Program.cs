using System.Net.Http.Headers;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using OsmSharp;
using OsmSharp.Streams;

static string GetRequiredEnv(string key)
{
    var value = Environment.GetEnvironmentVariable(key);
    if (string.IsNullOrWhiteSpace(value))
        throw new InvalidOperationException($"Missing environment variable: {key}");
    return value;
}

static async Task DownloadIfMissingAsync(string url, string path, CancellationToken ct)
{
    if (File.Exists(path) && new FileInfo(path).Length > 0)
        return;

    Directory.CreateDirectory(Path.GetDirectoryName(path)!);

    using var http = new HttpClient();
    http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("OsmImporter", "1.0"));

    using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
    resp.EnsureSuccessStatusCode();

    await using var inStream = await resp.Content.ReadAsStreamAsync(ct);
    await using var outStream = File.Create(path);
    await inStream.CopyToAsync(outStream, ct);
}

var ct = CancellationToken.None;

var connectionString = GetRequiredEnv("ConnectionStrings__Default");
var pbfUrl = GetRequiredEnv("OSM_PBF_URL");
var pbfPath = Environment.GetEnvironmentVariable("OSM_PBF_PATH") ?? "/data/region.osm.pbf";
var maxFeatures = int.TryParse(Environment.GetEnvironmentVariable("IMPORT_MAX"), out var tmpMax) ? tmpMax : 200_000;
var bboxRaw = Environment.GetEnvironmentVariable("IMPORT_BBOX");

double? minLat = null, minLon = null, maxLat = null, maxLon = null;
if (!string.IsNullOrWhiteSpace(bboxRaw))
{
    var parts = bboxRaw.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    if (parts.Length == 4
        && double.TryParse(parts[0], out var a)
        && double.TryParse(parts[1], out var b)
        && double.TryParse(parts[2], out var c)
        && double.TryParse(parts[3], out var d))
    {
        minLat = Math.Min(a, c);
        maxLat = Math.Max(a, c);
        minLon = Math.Min(b, d);
        maxLon = Math.Max(b, d);
    }
    else
    {
        throw new InvalidOperationException($"Bad IMPORT_BBOX format: {bboxRaw}. Expected: minLat,minLon,maxLat,maxLon");
    }
}

Console.WriteLine($"Downloading PBF if missing: {pbfUrl}");
await DownloadIfMissingAsync(pbfUrl, pbfPath, ct);
Console.WriteLine($"PBF ready: {pbfPath}");
if (minLat is not null)
    Console.WriteLine($"Filtering by bbox: lat[{minLat},{maxLat}] lon[{minLon},{maxLon}]");

// What we import: POI-like nodes with these tag keys.
var typeKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
{
    "amenity",
    "shop",
    "tourism",
    "leisure",
    "office",
    "craft",
    "healthcare",
    "education",
    "public_transport"
};

await using var conn = new NpgsqlConnection(connectionString);
await conn.OpenAsync(ct);

await using (var cmd = new NpgsqlCommand("""
    INSERT INTO osm_features (osm_id, osm_type, name, object_type, tags, geom)
    VALUES (@osm_id, @osm_type, @name, @object_type, @tags::jsonb,
            ST_SetSRID(ST_MakePoint(@lon, @lat), 4326)::geography)
    ON CONFLICT (osm_id) DO UPDATE SET
        name = EXCLUDED.name,
        object_type = EXCLUDED.object_type,
        tags = EXCLUDED.tags,
        geom = EXCLUDED.geom;
    """, conn))
{
    cmd.Parameters.Add("osm_id", NpgsqlDbType.Bigint).Value = 0L;
    cmd.Parameters.Add("osm_type", NpgsqlDbType.Text).Value = "node";
    cmd.Parameters.Add("name", NpgsqlDbType.Text).Value = DBNull.Value;
    cmd.Parameters.Add("object_type", NpgsqlDbType.Text).Value = "amenity";
    cmd.Parameters.Add("tags", NpgsqlDbType.Text).Value = "{}";
    cmd.Parameters.Add("lon", NpgsqlDbType.Double).Value = 0d;
    cmd.Parameters.Add("lat", NpgsqlDbType.Double).Value = 0d;

    int inserted = 0;

    await using var fs = File.OpenRead(pbfPath);
    var source = new PBFOsmStreamSource(fs);

    foreach (var element in source)
    {
        if (inserted >= maxFeatures)
            break;

        if (element.Type != OsmGeoType.Node)
            continue;

        var node = (Node)element;
        if (node.Id is null || node.Latitude is null || node.Longitude is null)
            continue;

        if (minLat is not null)
        {
            var lat = node.Latitude.Value;
            var lon = node.Longitude.Value;
            if (lat < minLat.Value || lat > maxLat!.Value || lon < minLon!.Value || lon > maxLon!.Value)
                continue;
        }

        var tags = node.Tags;
        if (tags is null || tags.Count == 0)
            continue;

        string? objectType = null;
        foreach (var k in typeKeys)
        {
            if (tags.ContainsKey(k))
            {
                objectType = k;
                break;
            }
        }
        if (objectType is null)
            continue;

        tags.TryGetValue("name", out var name);
        var tagsJson = JsonSerializer.Serialize(tags.ToDictionary(t => t.Key, t => t.Value));

        cmd.Parameters["osm_id"].Value = node.Id.Value;
        cmd.Parameters["osm_type"].Value = "node";
        cmd.Parameters["name"].Value = (object)name ?? DBNull.Value;
        cmd.Parameters["object_type"].Value = objectType;
        cmd.Parameters["tags"].Value = tagsJson;
        cmd.Parameters["lon"].Value = node.Longitude.Value;
        cmd.Parameters["lat"].Value = node.Latitude.Value;

        await cmd.ExecuteNonQueryAsync(ct);
        inserted++;

        if (inserted % 10_000 == 0)
            Console.WriteLine($"Imported: {inserted:N0}");
    }

    Console.WriteLine($"Done. Imported/upserted: {inserted:N0}");
}
